using DaggerfallWorkshop.Game;
using DaggerfallWorkshop.Game.Entity;
using DaggerfallWorkshop.Game.Serialization;
using UnityEngine;

namespace IliacHorizon
{
    internal sealed class DebugFlight : MonoBehaviour
    {
        const float flightSpeed = 40f;
        const float boostMultiplier = 12f;
        static readonly int noclipLayer = LayerMask.NameToLayer("NoclipLayer");
        PlayerEntity player;
        LevitateMotor motor;
        CharacterController controller;
        bool originalMotorEnabled;
        int originalLayer;
        bool originalLevitation;

        void OnEnable()
        {
            SaveLoadManager.OnStartLoad += OnStartLoad;
        }

        void OnDisable()
        {
            SaveLoadManager.OnStartLoad -= OnStartLoad;
            StopFlight();
        }

        void OnStartLoad(SaveData_v1 saveData)
        {
            StopFlight();
        }

        void Update()
        {
            if (!GameManager.HasInstance)
            {
                StopFlight();
                return;
            }

            var game = GameManager.Instance;
            if (player != null && (!controller || game.PlayerEntity != player || !player.NoClipMode ||
                game.IsPlayerInside || game.PlayerDeath.DeathInProgress))
                StopFlight();

            if (!game.IsPlayingGame() || !game.IsPlayerOnHUD || game.IsPlayerInside ||
                game.PlayerDeath.DeathInProgress)
                return;

            if (!Input.GetKeyDown(KeyCode.F7))
            {
                if (player != null)
                    Move(game.MainCamera);
                return;
            }

            if (player != null)
            {
                StopFlight();
                DaggerfallUI.AddHUDText("Iliac Bay Enhancements - Horizon flight off");
                return;
            }

            var entity = game.PlayerEntity;
            var playerMotor = game.PlayerMotor;
            var levitation = playerMotor ? playerMotor.GetComponent<LevitateMotor>() : null;
            if (entity == null || entity.NoClipMode || !levitation || !game.PlayerController || noclipLayer < 0)
                return;

            player = entity;
            motor = levitation;
            controller = game.PlayerController;
            originalLayer = controller.gameObject.layer;
            originalLevitation = motor.IsLevitating;
            originalMotorEnabled = motor.enabled;
            player.NoClipMode = true;
            motor.IsLevitating = true;
            motor.enabled = false;
            controller.gameObject.layer = noclipLayer;
            DaggerfallUI.AddHUDText("Iliac Bay Enhancements - Horizon flight on");
        }

        void Move(Camera camera)
        {
            if (!camera || !controller.enabled)
                return;

            var input = InputManager.Instance;
            Vector3 right = Vector3.ProjectOnPlane(camera.transform.right, Vector3.up).normalized;
            Vector3 forward = Vector3.Cross(right, Vector3.up);
            Vector3 direction = right * input.Horizontal + forward * input.Vertical;
            if (Input.GetKey(KeyCode.Space))
                direction += Vector3.up;
            if (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl))
                direction += Vector3.down;
            bool boost = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            float speed = boost ? flightSpeed * boostMultiplier : flightSpeed;
            controller.Move(Vector3.ClampMagnitude(direction, 1f) * (speed * Time.deltaTime));
        }

        void StopFlight()
        {
            if (player == null)
                return;

            bool ownedNoclip = player.NoClipMode;
            player.NoClipMode = false;
            if (motor)
            {
                if (ownedNoclip)
                    motor.IsLevitating = originalLevitation;
                motor.enabled = originalMotorEnabled;
            }
            if (controller && controller.gameObject.layer == noclipLayer)
                controller.gameObject.layer = originalLayer;

            player = null;
            motor = null;
            controller = null;
        }
    }
}
