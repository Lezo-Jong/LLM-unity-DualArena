using AIvsPlayer.AI;
using AIvsPlayer.Combat;
using AIvsPlayer.GameState;
using AIvsPlayer.LLM;
using AIvsPlayer.PlayerSide;
using AIvsPlayer.Research;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace AIvsPlayer.EditorTools
{
    /// <summary>
    /// 메뉴 한 번으로 Phase 1~2 실행 가능한 씬을 통째로 만들어 준다.
    ///
    /// [왜 이게 필요한가]
    /// 이 시스템은 컴포넌트 20여 개 + 인스펙터 참조 30여 개로 구성된다.
    /// 손으로 연결하면 반드시 하나를 빠뜨리고, 그 결과는 조용한 NullReferenceException 이다.
    /// 씬 구성을 코드로 고정해 두면
    ///   (1) 처음 세팅이 1초로 끝나고
    ///   (2) 실험 조건을 바꿔 씬을 다시 만들 때 사람이 개입하지 않으므로
    ///       "씬 세팅 차이"라는 교란변수가 원천적으로 사라진다.
    /// 즉 이건 편의 기능이 아니라 실험 재현성 장치다.
    ///
    /// 사용법: 상단 메뉴 → AIvsPlayer → Build Sandbox Scene (Phase 1-2)
    /// </summary>
    public static class SceneBootstrapper
    {
        private const string StatsFolder = "Assets/ScriptableObjects";
        private const string StatsPath = StatsFolder + "/CombatStats_Shared.asset";
        private const string FighterLayerName = "Fighter";

        [MenuItem("AIvsPlayer/Build Sandbox Scene (Phase 1-2)", false, 0)]
        public static void BuildScene()
        {
            if (Application.isPlaying)
            {
                EditorUtility.DisplayDialog("AIvsPlayer", "Play 모드를 먼저 종료해 주세요.", "확인");
                return;
            }

            if (Object.FindAnyObjectByType<GameStateManager>() != null)
            {
                bool ok = EditorUtility.DisplayDialog("AIvsPlayer",
                    "이 씬에 이미 GameStateManager가 있습니다.\n" +
                    "새 씬을 만들어서 다시 실행하시는 걸 권장합니다.\n\n그래도 계속할까요?",
                    "계속", "취소");
                if (!ok) return;
            }

            int fighterLayer = EnsureLayer(FighterLayerName);
            if (fighterLayer < 0)
            {
                EditorUtility.DisplayDialog("AIvsPlayer",
                    "빈 Layer 슬롯이 없어 'Fighter' 레이어를 만들 수 없습니다.\n" +
                    "Project Settings > Tags and Layers 에서 직접 추가해 주세요.", "확인");
                return;
            }

            CombatStats stats = EnsureStatsAsset();

            // ── 환경 ──
            GameObject ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.localScale = new Vector3(3f, 1f, 3f);   // 30 x 30 m

            GameObject arenaCenter = new GameObject("ArenaCenter");

            // 아레나 경계를 눈에 보이게 — 플레이어가 어디까지 물러설 수 있는지 알아야
            // 경계가 전술적 긴장으로 작동한다.
            GameObject ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            ring.name = "ArenaFloorRing";
            ring.transform.localScale = new Vector3(24f, 0.01f, 24f);   // 반지름 12m
            ring.transform.position = new Vector3(0f, 0.02f, 0f);
            Object.DestroyImmediate(ring.GetComponent<Collider>());
            ApplyColor(ring, new Color(0.16f, 0.17f, 0.20f));
            GameObject playerSpawn = new GameObject("Spawn_Player");
            playerSpawn.transform.position = new Vector3(0f, 1f, -3f);
            playerSpawn.transform.rotation = Quaternion.Euler(0f, 0f, 0f);
            GameObject agentSpawn = new GameObject("Spawn_Agent");
            agentSpawn.transform.position = new Vector3(0f, 1f, 3f);
            agentSpawn.transform.rotation = Quaternion.Euler(0f, 180f, 0f);

            EnsureLight();
            Camera cam = EnsureCamera();

            // ── 전투 참가자 ──
            GameObject player = CreateFighter("Player", playerSpawn.transform, fighterLayer,
                stats, Combatant.Side.Player, new Color(0.25f, 0.55f, 1f));
            GameObject agent = CreateFighter("Agent_RuleBased", agentSpawn.transform, fighterLayer,
                stats, Combatant.Side.AgentA, new Color(1f, 0.35f, 0.3f));

            // Player 전용
            var input = player.AddComponent<PlayerInputController>();
            SetRef(input, "cameraTransform", cam != null ? cam.transform : null);

            // Agent 전용 — 순서 주의: Brain 을 먼저 붙여야 Controller에 참조로 넣을 수 있다
            agent.AddComponent<PerceptionSystem>();
            agent.AddComponent<ActionExecutor>();
            var brain = agent.AddComponent<RuleBasedBrain>();
            var controller = agent.AddComponent<AIAgentController>();
            SetRef(controller, "primaryBrainComponent", brain);
            SetRef(controller, "fallbackBrainComponent", brain);

            // ── 매니저 ──
            GameObject managers = new GameObject("Managers");

            var gsm = managers.AddComponent<GameStateManager>();
            var so = new SerializedObject(gsm);
            so.FindProperty("arenaCenter").objectReferenceValue = arenaCenter.transform;
            so.FindProperty("arenaRadius").floatValue = 12f;
            so.FindProperty("player").objectReferenceValue = player.GetComponent<Combatant>();
            so.FindProperty("agent").objectReferenceValue = agent.GetComponent<Combatant>();
            so.ApplyModifiedPropertiesWithoutUndo();

            var match = managers.AddComponent<MatchManager>();
            var mso = new SerializedObject(match);
            mso.FindProperty("gameState").objectReferenceValue = gsm;
            mso.FindProperty("player").objectReferenceValue = player.GetComponent<Combatant>();
            mso.FindProperty("agent").objectReferenceValue = agent.GetComponent<Combatant>();
            mso.FindProperty("spawn").FindPropertyRelative("playerSpawn").objectReferenceValue = playerSpawn.transform;
            mso.FindProperty("spawn").FindPropertyRelative("agentSpawn").objectReferenceValue = agentSpawn.transform;
            mso.FindProperty("conditionLabel").stringValue = "A_rule";
            mso.ApplyModifiedPropertiesWithoutUndo();

            // 대본 상대 — 통제 실험용. 기본값은 비활성이며, 켜는 순간
            // PlayerInputController를 스스로 끄고 플레이어를 대신 조작한다.
            var scripted = player.AddComponent<ScriptedOpponent>();
            scripted.enabled = false;

            var logger = managers.AddComponent<EpisodeLogger>();
            SetRef(logger, "match", match);
            SetRef(logger, "agentController", controller);
            SetRef(logger, "scripted", scripted);

            // 프레임 상한 — 로컬 LLM과 GPU를 나눠 쓰기 위해 반드시 필요하다.
            managers.AddComponent<FrameRateGuard>();

            // 참가자용 전투 UI (실험 중에도 켜 둔다)
            var combatHud = managers.AddComponent<CombatHUD>();
            SetRef(combatHud, "gameState", gsm);

            var hud = managers.AddComponent<AgentDebugHUD>();
            SetRef(hud, "agentController", controller);
            SetRef(hud, "perception", agent.GetComponent<PerceptionSystem>());
            SetRef(hud, "match", match);

            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            Selection.activeGameObject = agent;

            Debug.Log("[AIvsPlayer] 씬 구성 완료. Play 를 누르고 F1 로 디버그 HUD를 토글하세요.\n" +
                      "조작: WASD 이동 / 좌클릭 공격 / 우클릭 가드 / Space 회피");
        }

        // ── Phase 4: 조건 전환 ──

        [MenuItem("AIvsPlayer/Switch Agent to Generative Brain (B)", false, 20)]
        public static void SwitchToGenerative()
        {
            AIAgentController controller = Object.FindAnyObjectByType<AIAgentController>();
            if (controller == null)
            {
                EditorUtility.DisplayDialog("AIvsPlayer",
                    "씬에 AIAgentController가 없습니다. 먼저 Build Sandbox Scene을 실행하세요.", "확인");
                return;
            }

            GameObject go = controller.gameObject;
            LLMSettings settings = EnsureLLMSettingsAsset();

            // Unity의 Object는 '가짜 null'을 쓰므로 ?? 연산자를 쓰면 안 된다.
            // 파괴된 컴포넌트에 대해 ?? 는 null 로 치지 않아 조용한 버그가 된다.
            LLMClient client = go.GetComponent<LLMClient>();
            if (client == null) client = go.AddComponent<LLMClient>();
            SetRef(client, "settings", settings);

            LLMBrain brain = go.GetComponent<LLMBrain>();
            if (brain == null) brain = go.AddComponent<LLMBrain>();
            SetRef(brain, "client", client);

            RuleBasedBrain rule = go.GetComponent<RuleBasedBrain>();
            if (rule == null) rule = go.AddComponent<RuleBasedBrain>();

            SetRef(controller, "primaryBrainComponent", brain);
            SetRef(controller, "fallbackBrainComponent", rule);   // LLM 실패 시 즉시 대체

            SetCondition("B_llm");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            Selection.activeGameObject = go;

            Debug.Log("[AIvsPlayer] 조건 B (Generative) 로 전환했습니다.\n" +
                      "Ollama가 실행 중인지 먼저 AIvsPlayer → LLM Test Window 에서 확인하세요.");
        }

        [MenuItem("AIvsPlayer/Switch Agent to Rule Brain (A)", false, 21)]
        public static void SwitchToRule()
        {
            AIAgentController controller = Object.FindAnyObjectByType<AIAgentController>();
            if (controller == null)
            {
                EditorUtility.DisplayDialog("AIvsPlayer",
                    "씬에 AIAgentController가 없습니다.", "확인");
                return;
            }

            GameObject go = controller.gameObject;
            RuleBasedBrain rule = go.GetComponent<RuleBasedBrain>();
            if (rule == null) rule = go.AddComponent<RuleBasedBrain>();

            SetRef(controller, "primaryBrainComponent", rule);
            SetRef(controller, "fallbackBrainComponent", rule);

            SetCondition("A_rule");
            EditorSceneManager.MarkSceneDirty(SceneManager.GetActiveScene());
            Debug.Log("[AIvsPlayer] 조건 A (Rule-Based) 로 전환했습니다.");
        }

        private static void SetCondition(string label)
        {
            MatchManager match = Object.FindAnyObjectByType<MatchManager>();
            if (match == null) return;
            var so = new SerializedObject(match);
            so.FindProperty("conditionLabel").stringValue = label;
            so.ApplyModifiedPropertiesWithoutUndo();
        }

        private static LLMSettings EnsureLLMSettingsAsset()
        {
            const string path = StatsFolder + "/LLMSettings_Default.asset";
            var existing = AssetDatabase.LoadAssetAtPath<LLMSettings>(path);
            if (existing != null) return existing;

            if (!AssetDatabase.IsValidFolder(StatsFolder))
                AssetDatabase.CreateFolder("Assets", "ScriptableObjects");

            var settings = ScriptableObject.CreateInstance<LLMSettings>();
            AssetDatabase.CreateAsset(settings, path);
            AssetDatabase.SaveAssets();
            Debug.Log($"[AIvsPlayer] LLMSettings 생성: {path}\n" +
                      "기본값은 로컬 Ollama(http://localhost:11434/v1/chat/completions, qwen2.5:7b)입니다.");
            return settings;
        }

        // ── 파츠 생성 ──

        private static GameObject CreateFighter(string name, Transform spawn, int layer,
            CombatStats stats, Combatant.Side side, Color color)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = name;
            go.layer = layer;
            go.transform.SetPositionAndRotation(spawn.position, spawn.rotation);

            // CharacterController 와 CapsuleCollider 가 둘 다 있으면 공격 판정이 두 번 잡힌다.
            var capsuleCollider = go.GetComponent<Collider>();
            if (capsuleCollider != null) Object.DestroyImmediate(capsuleCollider);

            var cc = go.AddComponent<CharacterController>();
            cc.height = 2f;
            cc.radius = 0.4f;
            cc.center = Vector3.zero;

            // 정면을 눈으로 확인할 수 있도록 표식 하나
            GameObject nose = GameObject.CreatePrimitive(PrimitiveType.Cube);
            nose.name = "FacingMarker";
            nose.transform.SetParent(go.transform, false);
            nose.transform.localPosition = new Vector3(0f, 0.5f, 0.45f);
            nose.transform.localScale = new Vector3(0.25f, 0.25f, 0.25f);
            Object.DestroyImmediate(nose.GetComponent<Collider>());

            GameObject attackOrigin = new GameObject("AttackOrigin");
            attackOrigin.transform.SetParent(go.transform, false);
            attackOrigin.transform.localPosition = new Vector3(0f, 0f, 0.6f);

            go.AddComponent<CharacterMotor>();

            // 아레나 밖으로 떨어지지 않게 가둔다.
            go.AddComponent<ArenaConfinement>();

            var health = go.AddComponent<Health>();
            SetRef(health, "stats", stats);

            var combat = go.AddComponent<CombatController>();
            var cso = new SerializedObject(combat);
            cso.FindProperty("stats").objectReferenceValue = stats;
            cso.FindProperty("attackOrigin").objectReferenceValue = attackOrigin.transform;
            cso.FindProperty("targetMask").intValue = 1 << layer;   // Fighter 레이어만 때린다
            cso.ApplyModifiedPropertiesWithoutUndo();

            var combatant = go.AddComponent<Combatant>();
            var bso = new SerializedObject(combatant);
            bso.FindProperty("side").enumValueIndex = (int)side;
            bso.FindProperty("displayName").stringValue = name;
            bso.ApplyModifiedPropertiesWithoutUndo();

            // 전투 단계를 색으로 드러낸다 — 선딜(노랑)과 후딜(회색)이 보여야
            // 플레이어가 반격을 학습하고, AI의 전략도 지각할 수 있다.
            go.AddComponent<CombatVisualizer>();

            ApplyColor(go, color);
            return go;
        }

        private static void ApplyColor(GameObject go, Color color)
        {
            var renderer = go.GetComponent<Renderer>();
            if (renderer == null) return;
            var mat = new Material(renderer.sharedMaterial);
            mat.color = color;
            renderer.sharedMaterial = mat;
        }

        private static Camera EnsureCamera()
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                GameObject camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                cam = camGo.AddComponent<Camera>();
                camGo.AddComponent<AudioListener>();
            }
            cam.transform.position = new Vector3(0f, 9f, -11f);
            cam.transform.LookAt(new Vector3(0f, 1f, 0f));
            return cam;
        }

        private static void EnsureLight()
        {
            if (Object.FindAnyObjectByType<Light>() != null) return;
            GameObject lightGo = new GameObject("Directional Light");
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
        }

        private static CombatStats EnsureStatsAsset()
        {
            var existing = AssetDatabase.LoadAssetAtPath<CombatStats>(StatsPath);
            if (existing != null) return existing;

            if (!AssetDatabase.IsValidFolder(StatsFolder))
                AssetDatabase.CreateFolder("Assets", "ScriptableObjects");

            var stats = ScriptableObject.CreateInstance<CombatStats>();
            AssetDatabase.CreateAsset(stats, StatsPath);
            AssetDatabase.SaveAssets();
            Debug.Log($"[AIvsPlayer] CombatStats 생성: {StatsPath}\n" +
                      "★ Player와 모든 Agent가 이 한 장을 공유합니다. 능력치는 여기서만 수정하세요.");
            return stats;
        }

        /// <summary>'Fighter' 레이어가 없으면 빈 슬롯(8~31)에 만들어 준다.</summary>
        private static int EnsureLayer(string layerName)
        {
            int existing = LayerMask.NameToLayer(layerName);
            if (existing >= 0) return existing;

            var tagManager = new SerializedObject(
                AssetDatabase.LoadAllAssetsAtPath("ProjectSettings/TagManager.asset")[0]);
            SerializedProperty layers = tagManager.FindProperty("layers");

            for (int i = 8; i < layers.arraySize; i++)
            {
                SerializedProperty slot = layers.GetArrayElementAtIndex(i);
                if (!string.IsNullOrEmpty(slot.stringValue)) continue;
                slot.stringValue = layerName;
                tagManager.ApplyModifiedProperties();
                return i;
            }
            return -1;
        }

        private static void SetRef(Object target, string fieldName, Object value)
        {
            var so = new SerializedObject(target);
            SerializedProperty prop = so.FindProperty(fieldName);
            if (prop == null)
            {
                Debug.LogWarning($"[AIvsPlayer] 필드를 찾지 못함: {target.GetType().Name}.{fieldName}");
                return;
            }
            prop.objectReferenceValue = value;
            so.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
