using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

namespace WEG.W22
{
    /// <summary>
    /// Movimento só com o corpo (andar e virar de verdade na sala) e controle da peça na mão:
    /// - o analógico não move nem gira o jogador (sem teleporte, sem pulo);
    /// - segurando uma peça, o analógico daquela mão aproxima/afasta e gira a peça;
    /// - recentralizar (segurar o botão Meta, ou o botão de menu do controle esquerdo) volta à posição inicial.
    /// </summary>
    public class W22Locomotion : MonoBehaviour
    {
        [Tooltip("Liga andar/virar pelo analógico. Desligado: o jogador se move só com o corpo; o analógico só mexe a peça.")]
        public bool stickLocomotion = false;
        public float moveSpeed = 1.6f;
        public float turnSpeed = 75f;
        [Tooltip("Velocidade (graus/s) com que o analógico gira a peça na mão.")]
        public float pieceRotateSpeed = 140f;
        public float deadZone = 0.2f;
        [Tooltip("Velocidade (m/s) com que o analógico aproxima/afasta a peça na mão.")]
        public float pushPullSpeed = 0.6f;
        [Tooltip("Distância mínima e máxima (m) entre a mão e o centro da peça.")]
        public float minDistance = 0.05f, maxDistance = 1.5f;

        XROrigin origin;
        Vector3 spawnPos;
        Vector3 spawnForward;
        bool recenterPending;
        bool menuWasPressed;

        Behaviour moveProvider;
        readonly List<Behaviour> turnProviders = new List<Behaviour>();

        // Pose original do ponto de pegada de cada mão (restaurada ao soltar).
        readonly Dictionary<Transform, Pose> attachRest = new Dictionary<Transform, Pose>();
        readonly List<XRInputSubsystem> subsystems = new List<XRInputSubsystem>();

        static readonly string[] Disabled =
        {
            "TeleportationProvider", "TeleportationArea", "TeleportationAnchor", "JumpProvider",
            "ClimbProvider", "ClimbTeleportInteractor", "GrabMoveProvider", "TwoHandedGrabMoveProvider", "SnapTurnProvider"
        };

        void Start()
        {
            origin = FindFirstObjectByType<XROrigin>();
            if (origin != null)
            {
                spawnPos = origin.transform.position;
                spawnForward = Flat(origin.transform.forward);
            }

            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (mb == null) continue;
                string n = mb.GetType().Name;
                foreach (var d in Disabled)
                    if (n == d) { mb.enabled = false; break; }
                if (n == "DynamicMoveProvider" || n == "ContinuousMoveProvider")
                {
                    moveProvider = mb;
                    mb.enabled = stickLocomotion;
                    SetProp(mb, "moveSpeed", moveSpeed);
                }
                else if (n == "ContinuousTurnProvider")
                {
                    turnProviders.Add(mb);
                    mb.enabled = stickLocomotion;
                    SetProp(mb, "turnSpeed", turnSpeed);
                }
                else if (n == "ControllerInputActionManager")
                {
                    // "Movimento contínuo" ligado nas duas mãos desativa as ações de teleporte e de giro do XRI;
                    // o andar em si fica a cargo do provedor (desligado sem stickLocomotion).
                    bool left = mb.gameObject.name.Contains("Left");
                    SetProp(mb, "smoothMotionEnabled", stickLocomotion ? left : true);
                    SetProp(mb, "smoothTurnEnabled", true);
                }
            }
            // Interatores e pontos de teleporte fora de cena (sem arco nem "pulo").
            foreach (var t in FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (t.name == "Teleport Interactor" || t.name == "Teleporte" || t.name == "Climb") t.gameObject.SetActive(false);

            SubsystemManager.GetSubsystems(subsystems);
            foreach (var s in subsystems) s.trackingOriginUpdated += OnTrackingOriginUpdated;
        }

        void OnDestroy()
        {
            foreach (var s in subsystems) if (s != null) s.trackingOriginUpdated -= OnTrackingOriginUpdated;
        }

        void OnTrackingOriginUpdated(XRInputSubsystem s) => recenterPending = true;

        static void SetProp(Object o, string name, object value)
        {
            var p = o.GetType().GetProperty(name);
            if (p != null && p.CanWrite) p.SetValue(o, value);
        }

        static Vector3 Flat(Vector3 v)
        {
            v.y = 0f;
            return v.sqrMagnitude > 1e-6f ? v.normalized : Vector3.forward;
        }

        /// <summary>Leva o jogador de volta ao ponto inicial, olhando para a frente original.</summary>
        public void Recenter()
        {
            if (origin == null || origin.Camera == null) return;
            var cam = origin.Camera.transform;
            float yaw = Vector3.SignedAngle(Flat(cam.forward), spawnForward, Vector3.up);
            origin.transform.RotateAround(cam.position, Vector3.up, yaw);
            var d = spawnPos - cam.position;
            d.y = spawnPos.y - origin.transform.position.y;
            origin.transform.position += d;
            Physics.SyncTransforms();
        }

        void LateUpdate()
        {
            // Botão de menu (☰) do controle esquerdo também recentraliza.
            var leftDev = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            bool menu = leftDev.isValid && leftDev.TryGetFeatureValue(CommonUsages.menuButton, out bool m) && m;
            if (menu && !menuWasPressed) recenterPending = true;
            menuWasPressed = menu;

            if (recenterPending)
            {
                recenterPending = false;
                Recenter();
            }
            UpdateHeldPieces();
        }

        /// <summary>
        /// Analógico da mão que segura a peça. X: gira em volta do eixo vertical (no próprio centro).
        /// Y: aproxima/afasta ao longo da direção do controle; com o gatilho apertado, tomba para frente/trás.
        /// </summary>
        public void ApplyStick(W22Part p, Transform attach, Transform hand, Vector2 stick, bool tilt, float dt)
        {
            var center = p.WorldCenter;
            var camRight = origin != null && origin.Camera != null ? Flat(origin.Camera.transform.right) : Vector3.right;
            float k = pieceRotateSpeed * dt;
            var r = Quaternion.AngleAxis(-stick.x * k, Vector3.up) * (tilt ? Quaternion.AngleAxis(stick.y * k, camRight) : Quaternion.identity);
            attach.SetPositionAndRotation(center + r * (attach.position - center), r * attach.rotation);

            if (tilt || Mathf.Abs(stick.y) < deadZone || hand == null) return;
            var dir = hand.forward;
            float dist = Vector3.Dot(center - hand.position, dir);
            float delta = stick.y * pushPullSpeed * dt;
            // Fora da faixa (ex.: pegou a peça encostada na mão): só deixa ir em direção à faixa.
            if (delta > 0f && dist + delta > maxDistance) delta = Mathf.Max(0f, maxDistance - dist);
            if (delta < 0f && dist + delta < minDistance) delta = Mathf.Min(0f, minDistance - dist);
            attach.position += dir * delta;
        }

        void UpdateHeldPieces()
        {
            bool leftHolding = false, rightHolding = false;
            var active = new HashSet<Transform>();
            foreach (var p in W22Part.All)
            {
                if (p == null || p.IsTool || !p.IsHeld) continue;
                var interactor = p.Grab.firstInteractorSelecting;
                if (interactor == null) continue;
                var attach = interactor.GetAttachTransform(p.Grab);
                if (attach == null) continue;
                bool left = interactor.handedness == InteractorHandedness.Left;
                if (left) leftHolding = true; else rightHolding = true;
                active.Add(attach);
                if (!attachRest.ContainsKey(attach)) attachRest[attach] = new Pose(attach.localPosition, attach.localRotation);

                var dev = InputDevices.GetDeviceAtXRNode(left ? XRNode.LeftHand : XRNode.RightHand);
                if (!dev.isValid || !dev.TryGetFeatureValue(CommonUsages.primary2DAxis, out Vector2 stick)) continue;
                if (stick.magnitude < deadZone) continue;

                bool tilt = dev.TryGetFeatureValue(CommonUsages.trigger, out float trig) && trig > 0.5f;
                ApplyStick(p, attach, interactor.transform, stick, tilt, Time.deltaTime);
            }

            // Com andar pelo analógico ligado, a mão que segura a peça não anda/gira o jogador.
            if (stickLocomotion)
            {
                if (moveProvider != null) moveProvider.enabled = !leftHolding;
                foreach (var t in turnProviders) if (t != null) t.enabled = !rightHolding;
            }

            // Soltou: o ponto de pegada daquela mão volta ao normal.
            if (attachRest.Count > active.Count)
            {
                var done = new List<Transform>();
                foreach (var kv in attachRest)
                    if (!active.Contains(kv.Key)) done.Add(kv.Key);
                foreach (var t in done)
                {
                    if (t != null) { t.localPosition = attachRest[t].position; t.localRotation = attachRest[t].rotation; }
                    attachRest.Remove(t);
                }
            }
        }
    }
}
