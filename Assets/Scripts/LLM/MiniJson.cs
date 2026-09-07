using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AIvsPlayer.LLM
{
    /// <summary>
    /// 의존성 없는 최소 JSON 파서 / 직렬화 헬퍼.
    ///
    /// [왜 직접 만드는가]
    /// JsonUtility는 Dictionary·중첩 배열·nullable을 다루지 못해 LLM 응답 파싱에 부적합하고,
    /// Newtonsoft를 쓰면 패키지 설치라는 실패 지점이 하나 늘어난다.
    /// 연구용 프로토타입은 "다른 PC에서 열었더니 안 되는" 상태를 최소화해야 하므로,
    /// 이 파일 하나로 외부 의존성을 0으로 만든다.
    ///
    /// [설계상 중요한 점]
    /// 이 파서는 UnityEngine을 참조하지 않는 순수 C#이다. 덕분에
    /// 에디터 밖(콘솔·CI)에서 실제 LLM 응답 샘플로 단위 테스트할 수 있다.
    /// LLM 출력 파싱은 실패 경로가 많은 지점이라, 테스트 가능성이 곧 안정성이다.
    ///
    /// 조회는 절대 예외를 던지지 않는다. 없는 키는 Missing을 반환하므로
    ///   json["choices"][0]["message"]["content"].AsString()
    /// 같은 체이닝이 응답 형태가 달라져도 그냥 null을 준다 → 호출부는 null만 검사하면 된다.
    /// </summary>
    public sealed class JsonValue
    {
        public enum Kind { Missing, Null, Bool, Number, String, Array, Object }

        public static readonly JsonValue Missing = new JsonValue { Type = Kind.Missing };

        public Kind Type = Kind.Null;
        public bool BoolValue;
        public double NumberValue;
        public string StringValue;
        public List<JsonValue> Items;
        public Dictionary<string, JsonValue> Members;

        public bool Exists { get { return Type != Kind.Missing && Type != Kind.Null; } }
        public bool IsObject { get { return Type == Kind.Object; } }
        public bool IsArray { get { return Type == Kind.Array; } }

        public int Count
        {
            get
            {
                if (Type == Kind.Array) return Items.Count;
                if (Type == Kind.Object) return Members.Count;
                return 0;
            }
        }

        public JsonValue this[string key]
        {
            get
            {
                JsonValue v;
                if (Type == Kind.Object && Members.TryGetValue(key, out v)) return v;
                return Missing;
            }
        }

        public JsonValue this[int index]
        {
            get
            {
                if (Type == Kind.Array && index >= 0 && index < Items.Count) return Items[index];
                return Missing;
            }
        }

        public string AsString(string fallback = null)
        {
            switch (Type)
            {
                case Kind.String: return StringValue;
                case Kind.Number: return NumberValue.ToString("0.####", CultureInfo.InvariantCulture);
                case Kind.Bool: return BoolValue ? "true" : "false";
                default: return fallback;
            }
        }

        public float AsFloat(float fallback = 0f)
        {
            if (Type == Kind.Number) return (float)NumberValue;
            float parsed;
            if (Type == Kind.String && float.TryParse(StringValue, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out parsed)) return parsed;
            return fallback;
        }

        public int AsInt(int fallback = 0)
        {
            if (Type == Kind.Number) return (int)Math.Round(NumberValue);
            return (int)AsFloat(fallback);
        }

        public bool AsBool(bool fallback = false)
        {
            if (Type == Kind.Bool) return BoolValue;
            if (Type == Kind.Number) return Math.Abs(NumberValue) > double.Epsilon;
            if (Type == Kind.String)
                return string.Equals(StringValue, "true", StringComparison.OrdinalIgnoreCase);
            return fallback;
        }
    }

    public static class MiniJson
    {
        // ── 파싱 ──

        public static bool TryParse(string text, out JsonValue value, out string error)
        {
            value = JsonValue.Missing;
            error = null;

            if (string.IsNullOrEmpty(text))
            {
                error = "empty input";
                return false;
            }

            int index = 0;
            try
            {
                JsonValue parsed = ParseValue(text, ref index);
                SkipWhitespace(text, ref index);
                value = parsed;
                return true;
            }
            catch (Exception e)
            {
                error = e.Message;
                return false;
            }
        }

        /// <summary>
        /// LLM이 붙이는 ```json 코드펜스나 앞뒤 잡담을 걷어내고
        /// 첫 번째로 완결되는 JSON 오브젝트만 잘라 낸다.
        /// 문자열 안의 중괄호와 이스케이프를 정확히 건너뛴다.
        /// </summary>
        public static string ExtractFirstObject(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;

            int start = raw.IndexOf('{');
            if (start < 0) return null;

            int depth = 0;
            bool inString = false;
            bool escaped = false;

            for (int i = start; i < raw.Length; i++)
            {
                char c = raw[i];

                if (inString)
                {
                    if (escaped) { escaped = false; continue; }
                    if (c == '\\') { escaped = true; continue; }
                    if (c == '"') inString = false;
                    continue;
                }

                if (c == '"') { inString = true; continue; }
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return raw.Substring(start, i - start + 1);
                }
            }
            return null;   // 닫히지 않음 (스트리밍 중 잘렸거나 깨진 응답)
        }

        private static JsonValue ParseValue(string s, ref int i)
        {
            SkipWhitespace(s, ref i);
            if (i >= s.Length) throw new FormatException("unexpected end of input");

            char c = s[i];
            switch (c)
            {
                case '{': return ParseObject(s, ref i);
                case '[': return ParseArray(s, ref i);
                case '"': return new JsonValue { Type = JsonValue.Kind.String, StringValue = ParseString(s, ref i) };
                case 't': Expect(s, ref i, "true"); return new JsonValue { Type = JsonValue.Kind.Bool, BoolValue = true };
                case 'f': Expect(s, ref i, "false"); return new JsonValue { Type = JsonValue.Kind.Bool, BoolValue = false };
                case 'n': Expect(s, ref i, "null"); return new JsonValue { Type = JsonValue.Kind.Null };
                default: return ParseNumber(s, ref i);
            }
        }

        private static JsonValue ParseObject(string s, ref int i)
        {
            var result = new JsonValue
            {
                Type = JsonValue.Kind.Object,
                Members = new Dictionary<string, JsonValue>()
            };
            i++; // '{'
            SkipWhitespace(s, ref i);
            if (i < s.Length && s[i] == '}') { i++; return result; }

            while (true)
            {
                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != '"') throw new FormatException("expected object key at " + i);
                string key = ParseString(s, ref i);

                SkipWhitespace(s, ref i);
                if (i >= s.Length || s[i] != ':') throw new FormatException("expected ':' at " + i);
                i++;

                result.Members[key] = ParseValue(s, ref i);

                SkipWhitespace(s, ref i);
                if (i >= s.Length) throw new FormatException("unterminated object");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == '}') { i++; return result; }
                throw new FormatException("expected ',' or '}' at " + i);
            }
        }

        private static JsonValue ParseArray(string s, ref int i)
        {
            var result = new JsonValue
            {
                Type = JsonValue.Kind.Array,
                Items = new List<JsonValue>()
            };
            i++; // '['
            SkipWhitespace(s, ref i);
            if (i < s.Length && s[i] == ']') { i++; return result; }

            while (true)
            {
                result.Items.Add(ParseValue(s, ref i));
                SkipWhitespace(s, ref i);
                if (i >= s.Length) throw new FormatException("unterminated array");
                if (s[i] == ',') { i++; continue; }
                if (s[i] == ']') { i++; return result; }
                throw new FormatException("expected ',' or ']' at " + i);
            }
        }

        private static string ParseString(string s, ref int i)
        {
            i++; // opening quote
            var sb = new StringBuilder();
            while (i < s.Length)
            {
                char c = s[i++];
                if (c == '"') return sb.ToString();

                if (c != '\\') { sb.Append(c); continue; }

                if (i >= s.Length) break;
                char esc = s[i++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (i + 4 > s.Length) throw new FormatException("bad \\u escape");
                        sb.Append((char)Convert.ToInt32(s.Substring(i, 4), 16));
                        i += 4;
                        break;
                    default: throw new FormatException("bad escape \\" + esc);
                }
            }
            throw new FormatException("unterminated string");
        }

        private static JsonValue ParseNumber(string s, ref int i)
        {
            int start = i;
            if (i < s.Length && (s[i] == '-' || s[i] == '+')) i++;
            while (i < s.Length)
            {
                char c = s[i];
                if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E' || c == '+' || c == '-') i++;
                else break;
            }

            string token = s.Substring(start, i - start);
            double parsed;
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                throw new FormatException("bad number '" + token + "'");
            return new JsonValue { Type = JsonValue.Kind.Number, NumberValue = parsed };
        }

        private static void Expect(string s, ref int i, string literal)
        {
            if (i + literal.Length > s.Length || string.CompareOrdinal(s, i, literal, 0, literal.Length) != 0)
                throw new FormatException("expected '" + literal + "' at " + i);
            i += literal.Length;
        }

        private static void SkipWhitespace(string s, ref int i)
        {
            while (i < s.Length)
            {
                char c = s[i];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') i++;
                else break;
            }
        }

        // ── 직렬화 ──

        /// <summary>JSON 문자열 리터럴용 이스케이프. 프롬프트에 개행·따옴표가 섞여도 안전하다.</summary>
        public static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length + 16);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        public static string Num(float v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
