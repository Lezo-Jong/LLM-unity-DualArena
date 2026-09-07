using System.IO;
using UnityEditor;
using UnityEngine;

namespace AIvsPlayer.EditorTools
{
    /// <summary>
    /// EpisodeLogger가 쓰는 폴더를 여는 메뉴.
    ///
    /// persistentDataPath는 플랫폼마다 다르고 Windows에서는 숨김 폴더(AppData) 아래라
    /// 탐색기로 직접 찾아가기 번거롭다. 로그를 못 찾아서 분석을 못 하는 일이
    /// 생각보다 자주 생기므로, 경로를 외우게 하는 대신 메뉴로 연다.
    /// </summary>
    public static class EpisodeLogTools
    {
        private static string EpisodeDir =>
            Path.Combine(Application.persistentDataPath, "episodes");

        [MenuItem("AIvsPlayer/Open Episode Log Folder", false, 200)]
        public static void OpenFolder()
        {
            string dir = EpisodeDir;
            if (!Directory.Exists(dir))
            {
                // 아직 한 번도 Play하지 않았거나 EpisodeLogger가 씬에 없는 경우.
                Directory.CreateDirectory(dir);
                Debug.LogWarning(
                    "[EpisodeLogTools] 로그 폴더가 없어서 새로 만들었습니다. 비어 있다면 원인은 둘 중 하나입니다:\n" +
                    "  1) 아직 Play를 누른 적이 없다\n" +
                    "  2) 씬에 EpisodeLogger 컴포넌트가 없다 (Managers 오브젝트를 확인하세요)\n" +
                    dir);
            }
            EditorUtility.RevealInFinder(dir + Path.DirectorySeparatorChar);
            Debug.Log($"[EpisodeLogTools] {dir}");
        }

        [MenuItem("AIvsPlayer/Copy Episode Log Path", false, 201)]
        public static void CopyPath()
        {
            EditorGUIUtility.systemCopyBuffer = EpisodeDir;
            Debug.Log($"[EpisodeLogTools] 경로를 클립보드에 복사했습니다:\n{EpisodeDir}");
        }

        [MenuItem("AIvsPlayer/Log Episode Log Summary", false, 202)]
        public static void Summary()
        {
            string dir = EpisodeDir;
            if (!Directory.Exists(dir))
            {
                Debug.LogWarning($"[EpisodeLogTools] 폴더가 없습니다: {dir}");
                return;
            }
            var files = Directory.GetFiles(dir, "*.jsonl");
            if (files.Length == 0)
            {
                Debug.LogWarning(
                    $"[EpisodeLogTools] .jsonl 파일이 없습니다.\n" +
                    "씬에 EpisodeLogger가 붙어 있고 활성화되어 있는지 확인하세요.\n" + dir);
                return;
            }
            System.Array.Sort(files);
            var sb = new System.Text.StringBuilder();
            sb.Append($"[EpisodeLogTools] {files.Length}개 파일\n{dir}\n");
            for (int i = 0; i < files.Length; i++)
            {
                var fi = new FileInfo(files[i]);
                sb.Append($"  {fi.Name}  {fi.Length / 1024f:0.0} KB  {fi.LastWriteTime:MM-dd HH:mm}\n");
            }
            Debug.Log(sb.ToString());
        }
    }
}
