using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using InputDevices = UnityEngine.XR.InputDevices;
using CommonUsages = UnityEngine.XR.CommonUsages;
using UnityEngine.XR.OpenXR.Features.Extensions.PerformanceSettings;
#if UNITY_EDITOR
using UnityEngine.XR.Interaction.Toolkit.Locomotion.Teleportation;
#endif

namespace WEG.W22
{
    /// <summary>
    /// Movimento só com o corpo (andar e virar de verdade na sala) e controle da peça na mão:
    /// - o analógico direito não move nem gira o jogador (sem pulo);
    /// - teletransporte opcional, desligado por padrão e ligado pelo menu (A + B do controle direito): com ele,
    ///   o analógico esquerdo para a frente mira, e soltar teleporta (piso da sala e âncoras da bancada e da linha);
    /// - segurando uma peça, o analógico daquela mão aproxima/afasta e gira a peça (e, na esquerda, não mira o teleporte);
    /// - recentralizar (segurar o botão Meta, ou o botão de menu do controle esquerdo) volta à posição inicial;
    /// - pegar é no gatilho do indicador e "ativar" (parafusadeira) no botão lateral (grip) — o inverso do padrão do XRI;
    /// - desempenho no Quest: renderização foveada.
    /// </summary>
    public class W22Locomotion : MonoBehaviour
    {
        /// <summary>
        /// Preferência da sessão para o teletransporte (padrão: desligado). É estática para sobreviver ao reload da cena,
        /// como W22Assist.Level; a nova instância aplica o valor no Start. Volta a desligada ao reabrir o app.
        /// </summary>
        public static bool TeleportPreference;

        /// <summary>Teletransporte ligado agora (mude por <see cref="SetTeleportEnabled"/>).</summary>
        public bool TeleportEnabled { get; private set; }

        /// <summary>
        /// Teletransporte em pausa: menu aberto ou peça em qualquer interator da mão esquerda (o analógico já está em uso).
        /// Ao terminar o motivo da pausa, ela só acaba quando o analógico esquerdo volta ao centro (abaixo de <see cref="deadZone"/>).
        /// </summary>
        public bool TeleportSuspended { get; private set; }

        [Tooltip("Liga andar/virar pelo analógico. Desligado: o jogador se move só com o corpo; o analógico só mexe a peça (e o esquerdo mira o teletransporte, se ligado pelo menu).")]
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

        // Teletransporte (achado no Start por nome de tipo, sem referenciar o assembly dos Starter Assets).
        readonly List<Behaviour> teleportBehaviours = new List<Behaviour>();   // TeleportationProvider, Area e Anchor
        readonly List<GameObject> teleportAnchors = new List<GameObject>();    // grupo "Teleporte" (âncoras da bancada e da linha)
        readonly List<GameObject> teleportInteractors = new List<GameObject>(); // "Teleport Interactor" de cada mão (arco)
        Behaviour leftInput, rightInput;                                        // ControllerInputActionManager de cada mão
        bool? leftSmooth, rightSmooth;                                          // último smoothMotionEnabled escrito
        bool menuSuspended, leftHoldingPiece;
        W22UI ui;
        Vector3 lastOriginPos;
        Quaternion lastOriginRot;

        // Pose original do ponto de pegada de cada mão (restaurada ao soltar).
        readonly Dictionary<Transform, Pose> attachRest = new Dictionary<Transform, Pose>();
        readonly List<XRInputSubsystem> subsystems = new List<XRInputSubsystem>();
        readonly HashSet<Transform> active = new HashSet<Transform>();
        readonly List<Transform> released = new List<Transform>();

        // Sempre desligados. O teletransporte (TeleportationProvider/Area/Anchor) é opcional e fica a cargo de SetTeleportEnabled.
        static readonly string[] Disabled =
        {
            "JumpProvider", "ClimbProvider", "ClimbTeleportInteractor",
            "GrabMoveProvider", "TwoHandedGrabMoveProvider", "SnapTurnProvider"
        };

        void Start()
        {
            origin = FindAnyObjectByType<XROrigin>();
            if (origin != null)
            {
                spawnPos = origin.transform.position;
                spawnForward = Flat(origin.transform.forward);
            }

            foreach (var mb in FindObjectsByType<MonoBehaviour>(FindObjectsInactive.Include))
            {
                if (mb == null) continue;
                string n = mb.GetType().Name;
                foreach (var d in Disabled)
                    if (n == d) { mb.enabled = false; break; }
                if (n == "TeleportationProvider" || n == "TeleportationArea" || n == "TeleportationAnchor")
                {
                    teleportBehaviours.Add(mb); // ligado/desligado por SetTeleportEnabled (no fim do Start)
                }
                else if (n == "DynamicMoveProvider" || n == "ContinuousMoveProvider")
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
                    // "Movimento contínuo" ligado desativa as ações de teleporte e de giro do XRI daquela mão;
                    // o andar em si fica a cargo do provedor (desligado sem stickLocomotion).
                    // smoothMotionEnabled é escrito por ApplyTeleportInput (depende de o teletransporte estar ligado).
                    if (mb.gameObject.name.Contains("Left")) leftInput = mb; else rightInput = mb;
                    SetProp(mb, "smoothTurnEnabled", true);
                }
            }
            // Pulo e escalada ficam sempre fora de cena; o arco e as âncoras do teletransporte só aparecem se ele estiver ligado.
            foreach (var t in FindObjectsByType<Transform>(FindObjectsInactive.Include))
            {
                if (t.name == "Climb") t.gameObject.SetActive(false);
                else if (t.name == "Teleporte") { teleportAnchors.Add(t.gameObject); t.gameObject.SetActive(false); }
                else if (t.name == "Teleport Interactor") { teleportInteractors.Add(t.gameObject); t.gameObject.SetActive(false); }
            }

            SubsystemManager.GetSubsystems(subsystems);
            foreach (var s in subsystems) s.trackingOriginUpdated += OnTrackingOriginUpdated;

            if (grabWithTrigger) SwapGrabAndActivate();
            ApplyFoveation();
            RequestPerformance();

            // Padrão: desligado (a preferência da sessão sobrevive ao reload da cena).
            SetTeleportEnabled(TeleportPreference);
            if (Debug.isDebugBuild)
                Debug.Log($"[W22] Teletransporte: {teleportBehaviours.Count} componentes ({Describe(teleportBehaviours)}), " +
                          $"{teleportAnchors.Count} grupo(s) de âncoras, {teleportInteractors.Count} interator(es) de arco, " +
                          $"gerenciadores de entrada: esquerdo {(leftInput != null ? "ok" : "ausente")}, direito {(rightInput != null ? "ok" : "ausente")}. Ligado: {TeleportEnabled}.");

            // Altura real da pessoa (chão como referência) e oficina ajustada à sala do Quest.
            ui = FindAnyObjectByType<W22UI>();
            if (origin != null)
            {
                origin.RequestedTrackingOriginMode = XROrigin.TrackingOriginMode.Floor;
                room = gameObject.AddComponent<W22RoomAdapter>();
                room.Init(origin, spawnPos, Mathf.Atan2(spawnForward.x, spawnForward.z) * Mathf.Rad2Deg, ui);
                origin.transform.GetPositionAndRotation(out lastOriginPos, out lastOriginRot);
            }
        }

        /// <summary>"Tipo em objeto" de cada componente, só para o registro de diagnóstico do Start.</summary>
        static string Describe(List<Behaviour> list)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var b in list)
            {
                if (b == null) continue;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(b.GetType().Name).Append(" em ").Append(b.gameObject.name);
            }
            return sb.ToString();
        }

#if UNITY_EDITOR
        /// <summary>
        /// Teste sem headset (chamado pelos menus de contexto do W22Menu): manda o TeleportationProvider levar o jogador até uma
        /// âncora e escreve no Console "[W22] Teste TP: ..." com o resultado. Com o teletransporte desligado (padrão) só informa o
        /// estado e não envia pedido, para o provedor não teletransportar sozinho quando for ligado depois.
        /// </summary>
        public System.Collections.IEnumerator TeleportSelfTest(string anchorName)
        {
            int active = 0, arcs = 0;
            foreach (var b in teleportBehaviours) if (b != null && b.enabled) active++;
            foreach (var g in teleportInteractors) if (g != null && g.activeSelf) arcs++;
            Debug.Log($"[W22] Teste TP: ligado={TeleportEnabled}, suspenso={TeleportSuspended}, componentes ativos={active}/{teleportBehaviours.Count}, arco ativo={arcs}/{teleportInteractors.Count}.");
            if (!TeleportEnabled)
            {
                Debug.Log("[W22] Teste TP: DESLIGADO (padrão). Nenhum pedido enviado. Ligue pelo menu (F2) e rode de novo.");
                yield break;
            }

            TeleportationProvider provider = null;
            TeleportationAnchor anchor = null;
            foreach (var b in teleportBehaviours)
            {
                if (b == null) continue;
                if (provider == null && b is TeleportationProvider p) provider = p;
                if (anchor == null && b is TeleportationAnchor a && a.gameObject.name == anchorName) anchor = a;
            }
            if (provider == null || anchor == null || origin == null || origin.Camera == null)
            {
                Debug.LogError($"[W22] Teste TP: FALHA. Faltou provedor ({provider != null}), âncora '{anchorName}' ({anchor != null}) ou XR Origin/câmera ({origin != null}).");
                yield break;
            }
            if (!provider.enabled)
            {
                Debug.LogError("[W22] Teste TP: FALHA. O TeleportationProvider está desligado mesmo com o teletransporte ligado.");
                yield break;
            }

            var target = anchor.teleportAnchorTransform != null ? anchor.teleportAnchorTransform : anchor.transform;
            var cam = origin.Camera.transform;
            var before = cam.position;
            var request = new TeleportRequest
            {
                destinationPosition = target.position,
                destinationRotation = target.rotation,
                requestTime = Time.time,
                matchOrientation = anchor.matchOrientation
            };
            bool queued = provider.QueueTeleportRequest(request);

            float waited = 0f, err = float.MaxValue;
            while (waited < 2f && err > 0.1f)
            {
                yield return null;
                waited += Time.unscaledDeltaTime;
                var now = cam.position;
                err = Vector2.Distance(new Vector2(now.x, now.z), new Vector2(target.position.x, target.position.z));
            }
            var after = cam.position;
            float moved = Vector2.Distance(new Vector2(before.x, before.z), new Vector2(after.x, after.z));
            string msg = $"pedido enfileirado={queued}, âncora={anchorName}, deslocou {moved:0.00} m, erro até o destino {err:0.00} m, em {waited:0.0} s.";
            if (queued && err <= 0.1f) Debug.Log("[W22] Teste TP: OK. " + msg);
            else Debug.LogError("[W22] Teste TP: FALHA. " + msg + " Sem LocomotionMediator no rig, ou provedor sem atualizar, o pedido nunca é executado.");
        }
#endif

        /// <summary>
        /// Liga ou desliga o teletransporte (padrão: desligado). Guarda a escolha em <see cref="TeleportPreference"/>.
        /// Ligado: analógico esquerdo para a frente mira e soltar teleporta, para o piso e para as âncoras;
        /// desligado: sem arco, sem âncoras e nada teleporta. O analógico direito nunca teleporta.
        /// </summary>
        public void SetTeleportEnabled(bool on)
        {
            TeleportEnabled = on;
            TeleportPreference = on;
            // Com andar pelo analógico (stickLocomotion) o teletransporte fica de fora, como sempre foi.
            bool live = on && !stickLocomotion;
            if (live && teleportBehaviours.Count == 0)
                Debug.LogWarning("[W22] Teletransporte ligado, mas nenhum TeleportationProvider/Area/Anchor foi encontrado na cena.");
            foreach (var b in teleportBehaviours) if (b != null) b.enabled = live;
            foreach (var g in teleportAnchors) if (g != null) g.SetActive(live);
            ApplyTeleportInput();
        }

        /// <summary>
        /// O menu (ou outro painel) abriu/fechou: com ele aberto o analógico não mira o teletransporte.
        /// Ao fechar, a mira só volta quando o analógico esquerdo estiver no centro (ver <see cref="TeleportSuspended"/>).
        /// </summary>
        public void SetTeleportSuspended(bool menuOpen)
        {
            menuSuspended = menuOpen;
            RefreshTeleportSuspended();
        }

        /// <summary>
        /// Chamado a cada quadro (UpdateHeldPieces). Sair da pausa reabilita a ação "Teleport Mode" do XRI, que é do tipo Value:
        /// com o analógico já inclinado para a frente ela dispararia na hora e o teletransporte começaria sozinho.
        /// Por isso a pausa só termina com o analógico esquerdo abaixo da zona morta (a leitura só acontece enquanto a saída espera).
        /// </summary>
        void RefreshTeleportSuspended()
        {
            bool suspended = menuSuspended || leftHoldingPiece || (TeleportSuspended && LeftStickPushed());
            if (suspended == TeleportSuspended) return;
            TeleportSuspended = suspended;
            ApplyTeleportInput();
        }

        /// <summary>Analógico esquerdo fora da zona morta? Sem leitura (controle ausente) conta como no centro. Sem alocação.</summary>
        bool LeftStickPushed()
        {
            var dev = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            return dev.isValid && dev.TryGetFeatureValue(CommonUsages.primary2DAxis, out Vector2 stick) && stick.magnitude >= deadZone;
        }

        /// <summary>
        /// Esquerda: smoothMotionEnabled = false liga o teletransporte no analógico (ações Teleport Mode e Cancel do XRI)
        /// e desliga o Move; true faz o contrário. Direita: sempre true (o analógico direito nunca teleporta).
        /// Com stickLocomotion ligado, o comportamento é o antigo (esquerda anda, direita gira).
        /// </summary>
        void ApplyTeleportInput()
        {
            bool aim = !stickLocomotion && TeleportEnabled && !TeleportSuspended;
            // Sem teleporte: encerra a mira em andamento sem teleportar (o interator desativado cancela a seleção).
            if (!aim) foreach (var g in teleportInteractors) if (g != null) g.SetActive(false);
            WriteSmoothMotion(leftInput, stickLocomotion || !aim, ref leftSmooth);
            WriteSmoothMotion(rightInput, !stickLocomotion, ref rightSmooth);
        }

        /// <summary>Só escreve quando o valor muda: o setter do XRI refaz as ações de locomoção a cada escrita.</summary>
        static void WriteSmoothMotion(Behaviour manager, bool smooth, ref bool? last)
        {
            if (manager == null || last == smooth) return;
            last = smooth;
            SetProp(manager, "smoothMotionEnabled", smooth);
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
            foreach (var mgr in FindObjectsByType<UnityEngine.XR.Interaction.Toolkit.Inputs.InputActionManager>(FindObjectsInactive.Include))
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
            if (menu)
            {
                if (ui != null && ui.AnyInteractiveUiOpen) ui.RedirectOpenUi();
                else if (!menuWasPressed) recenterPending = true;
            }
            menuWasPressed = menu;

            if (recenterPending)
            {
                recenterPending = false;
                // Com mapa da sala: refaz o ajuste onde a pessoa está; sem mapa: volta ao ponto inicial.
                if (room != null && room.HasRoom) StartCoroutine(AdaptSoon());
                else Recenter();
            }
            UpdateHeldPieces();
            RepositionUiIfMoved();
        }

        /// <summary>
        /// Teletransporte, recentralizar e ajuste da sala movem o XR Origin: o painel ou o menu aberto
        /// reaparece na frente da pessoa em vez de ficar para trás. Sem alocação (só compara a pose).
        /// </summary>
        void RepositionUiIfMoved()
        {
            if (origin == null) return;
            origin.transform.GetPositionAndRotation(out var pos, out var rot);
            if (pos == lastOriginPos && rot == lastOriginRot) return;
            lastOriginPos = pos;
            lastOriginRot = rot;
            if (ui != null) ui.Reposition();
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
                // A suspensão vale para qualquer mão que segure: o rotor aceita as duas, e a segunda mão não é a "primeira" do XRI.
                var holders = p.Grab.interactorsSelecting;
                for (int i = 0; i < holders.Count; i++)
                {
                    if (holders[i].handedness == InteractorHandedness.Left) leftHolding = true; else rightHolding = true;
                }
                // O analógico mexe a peça só pela primeira mão.
                var interactor = p.Grab.firstInteractorSelecting;
                if (interactor == null) continue;
                var attach = interactor.GetAttachTransform(p.Grab);
                if (attach == null) continue;
                bool left = interactor.handedness == InteractorHandedness.Left;
                active.Add(attach);
                if (!attachRest.ContainsKey(attach)) attachRest[attach] = new Pose(attach.localPosition, attach.localRotation);

                var dev = InputDevices.GetDeviceAtXRNode(left ? XRNode.LeftHand : XRNode.RightHand);
                if (!dev.isValid || !dev.TryGetFeatureValue(CommonUsages.primary2DAxis, out Vector2 stick)) continue;
                if (stick.magnitude < deadZone) continue;

                // Tombar: com o botão que não está segurando a peça (grip, se pegar é no gatilho).
                bool tilt = dev.TryGetFeatureValue(grabWithTrigger ? CommonUsages.gripButton : CommonUsages.triggerButton, out bool mod) && mod;
                ApplyStick(p, attach, interactor.transform, stick, tilt, Time.deltaTime);
            }

            // Com peça na mão esquerda o analógico esquerdo já mexe a peça: pausa a mira do teletransporte.
            leftHoldingPiece = leftHolding;
            RefreshTeleportSuspended();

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
