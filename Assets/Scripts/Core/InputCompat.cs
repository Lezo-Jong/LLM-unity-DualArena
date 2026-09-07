using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace AIvsPlayer.Core
{
    /// <summary>
    /// 입력 시스템 호환 계층 (Legacy Input Manager ↔ New Input System).
    ///
    /// [왜 필요한가]
    /// Unity 6의 새 프로젝트는 Active Input Handling 기본값이 "Input System Package (New)"라
    /// UnityEngine.Input 을 쓰면 런타임에 InvalidOperationException 이 난다.
    /// Player Settings를 "Both"로 바꾸면 당장은 해결되지만, 그 설정은
    /// 프로젝트 파일에 묶여 있어서 실험용 빌드를 다른 환경에서 열면 다시 깨진다.
    /// 연구용 프로토타입은 "내 PC에서만 되는" 상태를 피해야 하므로,
    /// 설정이 무엇이든 동작하도록 코드 레벨에서 흡수한다.
    ///
    /// [설계 원칙]
    /// 게임 코드는 키가 아니라 '의도(Move / Attack / Block / Dodge)'만 알면 된다.
    /// 이는 AI 쪽 구조와도 대칭이다 — Brain이 AgentActionType(의도)만 내고
    /// ActionExecutor가 실행을 맡는 것과 같은 분리다.
    ///
    /// New Input System 경로는 .inputactions 에셋 없이 저수준 디바이스 API만 쓴다.
    /// 참가자 PC마다 에셋 임포트 상태가 다를 여지를 없애기 위해서다.
    /// </summary>
    public static class InputCompat
    {
        /// <summary>이동 입력. x = 좌우, y = 전후. 범위 -1~1.</summary>
        public static Vector2 Move
        {
            get
            {
#if ENABLE_INPUT_SYSTEM
                var kb = Keyboard.current;
                if (kb == null) return Vector2.zero;
                float x = 0f, y = 0f;
                if (kb.aKey.isPressed || kb.leftArrowKey.isPressed) x -= 1f;
                if (kb.dKey.isPressed || kb.rightArrowKey.isPressed) x += 1f;
                if (kb.sKey.isPressed || kb.downArrowKey.isPressed) y -= 1f;
                if (kb.wKey.isPressed || kb.upArrowKey.isPressed) y += 1f;
                return new Vector2(x, y);
#else
                return new Vector2(Input.GetAxisRaw("Horizontal"), Input.GetAxisRaw("Vertical"));
#endif
            }
        }

        /// <summary>공격 — 이번 프레임에 눌림 (마우스 좌클릭).</summary>
        public static bool AttackPressed
        {
            get
            {
#if ENABLE_INPUT_SYSTEM
                return Mouse.current != null && Mouse.current.leftButton.wasPressedThisFrame;
#else
                return Input.GetKeyDown(KeyCode.Mouse0);
#endif
            }
        }

        /// <summary>가드 — 누르고 있는 동안 유지 (마우스 우클릭).</summary>
        public static bool BlockHeld
        {
            get
            {
#if ENABLE_INPUT_SYSTEM
                return Mouse.current != null && Mouse.current.rightButton.isPressed;
#else
                return Input.GetKey(KeyCode.Mouse1);
#endif
            }
        }

        /// <summary>회피 — 이번 프레임에 눌림 (Space).</summary>
        public static bool DodgePressed
        {
            get
            {
#if ENABLE_INPUT_SYSTEM
                return Keyboard.current != null && Keyboard.current.spaceKey.wasPressedThisFrame;
#else
                return Input.GetKeyDown(KeyCode.Space);
#endif
            }
        }

        /// <summary>디버그 HUD 토글 (F1). 실험 중에는 참가자가 누르지 못하게 할 것.</summary>
        public static bool ToggleDebugPressed
        {
            get
            {
#if ENABLE_INPUT_SYSTEM
                return Keyboard.current != null && Keyboard.current.f1Key.wasPressedThisFrame;
#else
                return Input.GetKeyDown(KeyCode.F1);
#endif
            }
        }

        /// <summary>전투 UI 토글 (F2). 참가자용 UI이므로 실험 중에는 켜 둔다.</summary>
        public static bool ToggleCombatHudPressed
        {
            get
            {
#if ENABLE_INPUT_SYSTEM
                return Keyboard.current != null && Keyboard.current.f2Key.wasPressedThisFrame;
#else
                return Input.GetKeyDown(KeyCode.F2);
#endif
            }
        }

        /// <summary>라운드 강제 재시작 (R). 디버깅용.</summary>
        public static bool RestartPressed
        {
            get
            {
#if ENABLE_INPUT_SYSTEM
                return Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame;
#else
                return Input.GetKeyDown(KeyCode.R);
#endif
            }
        }

        /// <summary>현재 어떤 입력 백엔드로 동작 중인지. 로그/HUD 확인용.</summary>
        public static string Backend
        {
#if ENABLE_INPUT_SYSTEM
            get { return "InputSystem(New)"; }
#else
            get { return "InputManager(Legacy)"; }
#endif
        }
    }
}
