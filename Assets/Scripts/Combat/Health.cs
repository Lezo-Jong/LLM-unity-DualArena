using System;
using UnityEngine;

namespace AIvsPlayer.Combat
{
    /// <summary>
    /// 체력 상태만 책임지는 최소 단위 컴포넌트.
    ///
    /// [아키텍처상 역할]
    /// GameState/Perception 계층이 읽어가는 '사실(fact)'의 원천 중 하나.
    /// LLM은 절대 체력을 상상해서는 안 되고 반드시 이 값에서 파생된
    /// GameStateSnapshot 만 보게 된다 (환각 방지의 출발점).
    /// </summary>
    public class Health : MonoBehaviour
    {
        [SerializeField] private CombatStats stats;

        public float Current { get; private set; }
        public float Max => stats != null ? stats.maxHp : 100f;
        public float Normalized => Max > 0f ? Current / Max : 0f;
        public bool IsDead => Current <= 0f;

        /// <summary>(피해량, 남은 체력)</summary>
        public event Action<float, float> OnDamaged;
        public event Action OnDied;
        public event Action OnReset;

        private void Awake()
        {
            if (stats == null)
                Debug.LogError($"[Health] CombatStats 미할당: {name}", this);
            ResetHealth();
        }

        public void ResetHealth()
        {
            Current = Max;
            OnReset?.Invoke();
        }

        /// <returns>실제로 적용된 피해량</returns>
        public float ApplyDamage(float amount)
        {
            if (IsDead || amount <= 0f) return 0f;

            float applied = Mathf.Min(amount, Current);
            Current -= applied;
            OnDamaged?.Invoke(applied, Current);

            if (Current <= 0f)
            {
                Current = 0f;
                OnDied?.Invoke();
            }
            return applied;
        }
    }
}
