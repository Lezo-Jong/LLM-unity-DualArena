using UnityEngine;

namespace AIvsPlayer.Combat
{
    /// <summary>
    /// 전투 상태를 색과 움직임으로 드러낸다.
    ///
    /// [왜 이게 '연출'이 아니라 '연구 장비'인가]
    /// 이 프로젝트의 핵심 주장은 "AI가 상황을 읽고 전략을 바꾼다"는 것이다.
    /// 그런데 플레이어가 선딜·후딜·회피·가드를 **눈으로 구분하지 못하면**
    /// AI가 아무리 정교하게 판단해도 그것을 지각할 수 없고,
    /// 지각되지 않은 지능은 설문에서 측정되지 않는다.
    ///
    /// 특히 두 색이 결정적이다.
    ///   노랑(AttackWindup)  — "지금 반응해야 한다"는 신호. 회피/방어 학습의 전제
    ///   회색(AttackRecovery) — "지금이 기회다"라는 신호. 반격 전략의 전제
    /// 이 둘이 보이지 않으면 전투는 그냥 서로 부딪히는 캡슐 두 개일 뿐이다.
    ///
    /// 애니메이션 에셋 없이 머티리얼 색과 스케일만 쓰므로 의존성이 없다.
    /// 나중에 실제 모델·애니메이션을 붙일 때 이 컴포넌트만 제거하면 된다.
    /// </summary>
    [RequireComponent(typeof(CombatController))]
    public class CombatVisualizer : MonoBehaviour
    {
        [Header("Renderer")]
        [Tooltip("비우면 자식에서 자동으로 찾는다.")]
        [SerializeField] private Renderer targetRenderer;

        [Header("Phase colors")]
        [SerializeField] private Color readyColor = new Color(0.25f, 0.55f, 1f);
        [Tooltip("공격 선딜 — 상대가 '읽고' 반응해야 하는 구간")]
        [SerializeField] private Color windupColor = new Color(1f, 0.85f, 0.2f);
        [Tooltip("공격 판정 발생")]
        [SerializeField] private Color activeColor = new Color(1f, 1f, 1f);
        [Tooltip("공격 후딜 — 상대의 반격 기회")]
        [SerializeField] private Color recoveryColor = new Color(0.35f, 0.35f, 0.38f);
        [SerializeField] private Color dodgeColor = new Color(0.3f, 0.95f, 0.95f);
        [SerializeField] private Color blockColor = new Color(0.2f, 0.4f, 0.9f);
        [SerializeField] private Color hitstunColor = new Color(1f, 0.25f, 0.2f);
        [SerializeField] private Color guardBreakColor = new Color(1f, 0.3f, 0.9f);
        [SerializeField] private Color deadColor = new Color(0.12f, 0.12f, 0.12f);

        [Header("Motion")]
        [Tooltip("공격 판정 순간 앞으로 살짝 늘어나는 정도")]
        [SerializeField] private float lungeScale = 1.35f;
        [Tooltip("피격 시 움츠러드는 정도")]
        [SerializeField] private float hitSquash = 0.8f;
        [SerializeField] private float scaleLerpSpeed = 14f;

        [Header("Flash")]
        [SerializeField] private float flashDuration = 0.15f;

        private CombatController _combat;
        private Material _material;
        private Vector3 _baseScale;
        private Color _flashColor;
        private float _flashUntil;

        private void Awake()
        {
            _combat = GetComponent<CombatController>();

            if (targetRenderer == null) targetRenderer = GetComponentInChildren<Renderer>();
            if (targetRenderer != null)
            {
                // material(sharedMaterial 아님)을 쓰면 이 오브젝트 전용 사본이 생겨
                // 두 전투자가 서로의 색에 영향을 주지 않는다.
                _material = targetRenderer.material;
                readyColor = _material.color;   // 프리팹에서 지정한 색을 기본색으로 삼는다
            }

            _baseScale = transform.localScale;
        }

        private void OnEnable()
        {
            _combat.OnDamagedBy += HandleDamaged;
            _combat.OnEvadedAttack += HandleEvaded;
            _combat.OnBlockedAttack += HandleBlocked;
        }

        private void OnDisable()
        {
            _combat.OnDamagedBy -= HandleDamaged;
            _combat.OnEvadedAttack -= HandleEvaded;
            _combat.OnBlockedAttack -= HandleBlocked;
        }

        private void Update()
        {
            if (_material == null) return;

            Color target = Time.time < _flashUntil ? _flashColor : ColorForPhase(_combat.Phase);
            _material.color = Color.Lerp(_material.color, target, Time.deltaTime * 18f);

            Vector3 targetScale = _baseScale;
            if (_combat.Phase == CombatPhase.AttackActive)
                targetScale = new Vector3(_baseScale.x, _baseScale.y, _baseScale.z * lungeScale);
            else if (_combat.Phase == CombatPhase.Hitstun)
                targetScale = new Vector3(_baseScale.x, _baseScale.y * hitSquash, _baseScale.z);

            transform.localScale = Vector3.Lerp(
                transform.localScale, targetScale, Time.deltaTime * scaleLerpSpeed);
        }

        private Color ColorForPhase(CombatPhase phase)
        {
            switch (phase)
            {
                case CombatPhase.AttackWindup: return windupColor;
                case CombatPhase.AttackActive: return activeColor;
                case CombatPhase.AttackRecovery: return recoveryColor;
                case CombatPhase.Dodge: return dodgeColor;
                case CombatPhase.Block: return blockColor;
                case CombatPhase.Hitstun: return hitstunColor;
                case CombatPhase.GuardBroken: return guardBreakColor;
                case CombatPhase.Dead: return deadColor;
                default: return readyColor;
            }
        }

        private void Flash(Color c)
        {
            _flashColor = c;
            _flashUntil = Time.time + flashDuration;
        }

        private void HandleDamaged(float amount, CombatController attacker) => Flash(hitstunColor);
        private void HandleEvaded(CombatController attacker) => Flash(dodgeColor);
        private void HandleBlocked(CombatController attacker) => Flash(blockColor);
    }
}
