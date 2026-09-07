using UnityEngine;

namespace AIvsPlayer.Research
{
    /// <summary>
    /// 프레임 레이트 상한을 걸어 GPU를 로컬 LLM과 나눠 쓴다.
    ///
    /// [왜 이게 필요한가 — 로컬 LLM 특유의 문제]
    /// Unity 에디터의 Game 뷰는 상한이 없으면 수백 fps로 렌더링하며 GPU를 포화시킨다.
    /// 그 상태에서 같은 GPU로 추론을 돌리면 LLM 지연이 몇 배로 늘어난다.
    /// 실측: 에디터 유휴 상태 779ms → Play 중 3015ms (약 4배).
    ///
    /// 이 전투 게임은 60fps면 충분하고, 남는 GPU는 전부 추론에 쓰는 편이
    /// 에이전트 품질에 훨씬 이득이다. 프레임을 60으로 묶는 것만으로
    /// 지연이 크게 줄고, 그만큼 LLM이 실제로 통제하는 시간 비율이 올라간다.
    ///
    /// [연구상 의미]
    /// 프레임 상한은 실험의 통제변수이기도 하다. 조건마다 프레임이 다르면
    /// LLM 지연이 달라지고, 그건 곧 에이전트의 반응 속도가 달라진다는 뜻이다.
    /// 모든 조건에서 동일한 값을 쓸 것.
    /// </summary>
    [DefaultExecutionOrder(-100)]
    public class FrameRateGuard : MonoBehaviour
    {
        [Tooltip("게임 프레임 상한. 낮출수록 LLM 추론에 GPU가 더 돌아간다. " +
                 "전투 판정은 물리 기반이 아니라 시간 기반이라 60이면 충분하다.")]
        [SerializeField] private int targetFrameRate = 60;

        [Tooltip("VSync를 끈다. 켜져 있으면 targetFrameRate가 무시되고 " +
                 "모니터 주사율(예: 144Hz)로 렌더링되어 GPU를 더 쓴다.")]
        [SerializeField] private bool disableVSync = true;

        [Tooltip("에디터에서 로그로 확인")]
        [SerializeField] private bool logOnStart = true;

        private void Awake()
        {
            if (disableVSync) QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = targetFrameRate;

            if (logOnStart)
                Debug.Log($"[FrameRateGuard] 프레임 상한 {targetFrameRate}fps, " +
                          $"vSync {(disableVSync ? "off" : "on")} — " +
                          "남는 GPU는 LLM 추론에 사용됩니다.");
        }
    }
}
