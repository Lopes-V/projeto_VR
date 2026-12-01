using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using InputDevices = UnityEngine.XR.InputDevices;
using CommonUsages = UnityEngine.XR.CommonUsages;
using UnityEngine.XR.OpenXR.Features.Extensions.PerformanceSettings;

namespace WEG.W22
{
    /// <summary>
    /// Movimento só com o corpo (andar e virar de verdade na sala) e controle da peça na mão:
    /// - o analógico não move nem gira o jogador (sem teleporte, sem pulo);
    /// - segurando uma peça, o analógico daquela mão aproxima/afasta e gira a peça;
    /// - recentralizar (segurar o botão Meta, ou o botão de menu do controle esquerdo) volta à posição inicial;
    /// - pegar é no gatilho do indicador e "ativar" (parafusadeira) no botão lateral (grip) — o inverso do padrão do XRI;
    /// - desempenho no Quest: renderização foveada.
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
        [Tooltip("Pegar com o gatilho (indicador) e ativar a ferramenta com o botão lateral (grip).")]
        public bool grabWithTrigger = true;
        [Tooltip("Renderização foveada no Quest (0 = desligada, 1 = máxima): menos pixels na borda da lente, mais quadros por segundo.")]
        [Range(0f, 1f)] public float foveation = 1f;

        XROrigin origin;
        W22RoomAdapter room;
        Vector3 spawnPos;
        Vector3 spawnForward;
        bool recenterPending;
        bool menuWasPressed;

        Behaviour moveProvider;
        readonly List<Behaviour> turnProviders = new List<Behaviour>();

        // Pose original do ponto de pegada de cada mão (restaurada ao soltar).
        readonly Dictionary<Transform, Pose> attachRest = new Dictionary<Transform, Pose>();
        readonly List<XRInputSubsystem> subsystems = new List<XRInputSubsystem>();
        readonly HashSet<Transform> active = new HashSet<Transform>();
        readonly List<Transform> released = new List<Transform>();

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

            if (grabWithTrigger) SwapGrabAndActivate();
            ApplyFoveation();
            RequestPerformance();

            // Altura real da pessoa (chão como referência) e oficina ajustada à sala do Quest.
            if (origin != null)
            {
                origin.RequestedTrackingOriginMode = XROrigin.TrackingOriginMode.Floor;
                room = gameObject.AddComponent<W22RoomAdapter>();
                room.Init(origin, spawnPos, Mathf.Atan2(spawnForward.x, spawnForward.z) * Mathf.Rad2Deg, FindAnyObjectByType<W22UI>());
            }
        }

        /// <summary>Pede ao Quest CPU/GPU em nível alto sustentado (menos quedas de quadro).</summary>
        static void RequestPerformance()
        {
            if (Application.isEditor) return;
            try
            {
                XrPerformanceSettingsFeature.SetPerformanceLevelHint(PerformanceDomain.Cpu, PerformanceLevelHint.SustainedHigh);
                XrPerformanceSettingsFeature.SetPerformanceLevelHint(PerformanceDomain.Gpu, PerformanceLevelHint.SustainedHigh);
            }
            catch (System.Exception e) { Debug.LogWarning("[W22] Dica de desempenho não aplicada: " + e.Message); }
        }

        /// <summary>Troca pegar (grip → gatilho) e ativar (gatilho → grip) nas ações do XRI, nas duas mãos.</summary>
        static void SwapGrabAndActivate()
        {
            foreach (var hand in new[] { "Left", "Right" })
            {
                var map = FindMap($"XRI {hand} Interaction");
                if (map == null) continue;
                string dev = $"<XRController>{{{hand}Hand}}/";
                Override(map, "Select", dev + "{GripButton}", dev + "{TriggerButton}");
                Override(map, "Select Value", dev + "{Grip}", dev + "{Trigger}");
                Override(map, "Activate", dev + "{TriggerButton}", dev + "{GripButton}");
                Override(map, "Activate Value", dev + "{Trigger}", dev + "{Grip}");
            }
        }

        static InputActionMap FindMap(string name)
        {
            foreach (var mgr in FindObjectsByType<UnityEngine.XR.Interaction.Toolkit.Inputs.InputActionManager>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (mgr.actionAssets != null)
                    foreach (var asset in mgr.actionAssets)
                    {
                        var m = asset != null ? asset.FindActionMap(name) : null;
                        if (m != null) return m;
                    }
            return null;
        }

        static void Override(InputActionMap map, string action, string from, string to)
        {
            var a = map.FindAction(action);
            if (a == null) return;
            for (int i = 0; i < a.bindings.Count; i++)
                if (a.bindings[i].path == from) a.ApplyBindingOverride(i, to);
        }

        void ApplyFoveation()
        {
            var displays = new List<XRDisplaySubsystem>();
            SubsystemManager.GetSubsystems(displays);
            foreach (var d in displays)
            {
                d.foveatedRenderingFlags = XRDisplaySubsystem.FoveatedRenderingFlags.None;
                d.foveatedRenderingLevel = foveation;
            }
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
                // Com mapa da sala: refaz o ajuste onde a pessoa está; sem mapa: volta ao ponto inicial.
                if (room != null && room.HasRoom) StartCoroutine(AdaptSoon());
                else Recenter();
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

        System.Collections.IEnumerator AdaptSoon()
        {
            yield return new WaitForSecondsRealtime(0.5f); // o Quest atualiza o mapa logo depois de recentralizar
            if (room == null || !room.Adapt()) Recenter();
        }

        void UpdateHeldPieces()
        {
            bool leftHolding = false, rightHolding = false;
            active.Clear();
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

                // Tombar: com o botão que não está segurando a peça (grip, se pegar é no gatilho).
                bool tilt = dev.TryGetFeatureValue(grabWithTrigger ? CommonUsages.gripButton : CommonUsages.triggerButton, out bool mod) && mod;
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
                released.Clear();
                foreach (var kv in attachRest)
                    if (!active.Contains(kv.Key)) released.Add(kv.Key);
                foreach (var t in released)
                {
                    if (t != null) { t.localPosition = attachRest[t].position; t.localRotation = attachRest[t].rotation; }
                    attachRest.Remove(t);
                }
            }
        }
    }
}
