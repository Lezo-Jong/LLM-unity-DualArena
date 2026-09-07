using System;
using AIvsPlayer.AI;
using AIvsPlayer.Core;
using UnityEngine;

namespace AIvsPlayer.GameState
{
    /// <summary>
    /// 라운드(에피소드) 수명주기 관리.
    ///
    /// [아키텍처상 역할]
    /// 연구용 프로토타입에서 '에피소드'는 통계의 단위다. 시작 조건이 매번 동일해야
    /// (같은 시작 거리, 같은 체력, 같은 스태미나) 라운드 간 비교가 가능하다.
    /// 이 클래스는 그 초기화를 한 곳에서 보장하고, 조건 전환(Agent A/B)도 담당한다.
    /// </summary>
    public class MatchManager : MonoBehaviour
    {
        [Serializable]
        public class Spawn
        {
            public Transform playerSpawn;
            public Transform agentSpawn;
        }

        [Header("References")]
        [SerializeField] private GameStateManager gameState;
        [SerializeField] private Combatant player;
        [SerializeField] private Combatant agent;
        [SerializeField] private Spawn spawn;

        [Header("Episode")]
        [SerializeField] private float roundTimeLimit = 90f;
        [SerializeField] private bool autoRestart = true;
        [SerializeField] private float restartDelay = 2f;

        [Header("Experiment condition")]
        [Tooltip("이번 세션의 조건 라벨. 로그 파일에 기록된다. 예: A_rule / B_llm")]
        [SerializeField] private string conditionLabel = "A_rule";

        public string ConditionLabel => conditionLabel;
        public int RoundIndex { get; private set; }
        public float RoundElapsed { get; private set; }
        public bool RoundActive { get; private set; }

        /// <summary>(roundIndex, 승자 라벨 or "draw")</summary>
        public event Action<int, string> OnRoundEnded;
        public event Action<int> OnRoundStarted;

        private float _restartAt;

        private void Start() => StartRound();

        public void StartRound()
        {
            RoundIndex++;
            RoundElapsed = 0f;
            RoundActive = true;

            ResetCombatant(player, spawn?.playerSpawn);
            ResetCombatant(agent, spawn?.agentSpawn);

            gameState?.ResetState();
            gameState?.BindOpponents();

            // 씬 검색(FindObjectsByType) 대신 에이전트가 스스로 등록한 목록을 쓴다.
            // Unity 버전에 따라 시그니처가 바뀌는 API를 피하고, 리셋 비용도 O(n)으로 고정된다.
            var agents = AIAgentController.ActiveAgents;
            for (int i = agents.Count - 1; i >= 0; i--)
                agents[i].ResetAgent();

            OnRoundStarted?.Invoke(RoundIndex);
        }

        private void ResetCombatant(Combatant c, Transform spawnPoint)
        {
            if (c == null) return;
            if (spawnPoint != null)
                c.Motor.Teleport(spawnPoint.position, spawnPoint.rotation);
            c.Health.ResetHealth();   // → CombatController.ResetCombat, Combatant.ClearHistory 연쇄 호출
        }

        private void Update()
        {
            if (!RoundActive)
            {
                if (autoRestart && Time.time >= _restartAt) StartRound();
                return;
            }

            RoundElapsed += Time.deltaTime;

            if (player == null || agent == null) return;

            bool playerDead = !player.IsAlive;
            bool agentDead = !agent.IsAlive;

            if (playerDead || agentDead)
            {
                EndRound(playerDead && agentDead ? "draw" : (agentDead ? "player" : "agent"));
            }
            else if (RoundElapsed >= roundTimeLimit)
            {
                // 시간 초과는 남은 체력 비율로 판정 (교착 상태를 무승부로 버리지 않기 위해)
                float p = player.Health.Normalized;
                float a = agent.Health.Normalized;
                EndRound(Mathf.Approximately(p, a) ? "draw" : (p > a ? "player" : "agent"));
            }
        }

        private void EndRound(string winner)
        {
            RoundActive = false;
            _restartAt = Time.time + restartDelay;
            OnRoundEnded?.Invoke(RoundIndex, winner);
        }
    }
}
