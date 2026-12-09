using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

namespace WEG.W22
{
    /// <summary>
    /// Máquina de estados do simulador (seção 10): Início, Organização, Montagem, Envio, Resultado.
    /// Valida peça, local e ordem a cada encaixe (RF09), aplica bordas (seção 6), pontuação e tempo (seção 7).
    /// Linha de produção: o 1º motor é montado com as peças organizadas na bancada; ao enviar, o motor
    /// passa pela inspeção (nota 0 a 10) e o próximo pedido chega pela esteira com o seu kit.
    /// </summary>
    public class W22GameManager : MonoBehaviour
    {
        public enum Phase { Start, Organization, Assembly, ReadyToShip, Shipping, Result }

        public W22GameConfig config;
        public W22UI ui;

        [Header("Linha de produção")]
        public W22ProductionLine line;
        [Tooltip("Palete do 1º pedido, já na estação de montagem.")]
        public GameObject stationPallet;
        [Tooltip("Modelos (inativos) das peças usadas para montar os kits.")]
        public Transform kitTemplates;
        [Tooltip("Caixa de peças: destino das peças que caem no chão.")]
        public BoxCollider crateArea;
        public W22DispatchButton dispatchButton;

        // Movimento e controle da peça na mão: W22Locomotion. Ajuste à sala real: W22RoomAdapter.
        // Alcance da prévia, encaixe automático, guia e física da peça solta: por nível (W22Assist).
        [Tooltip("Embaralha a posição das peças na caixa a cada partida (RF01).")]
        public bool shuffleCrate = true;
        [Tooltip("Mostra a prévia translúcida de onde a peça na mão vai encaixar.")]
        public bool snapPreview = true;

        public Phase CurrentPhase { get; private set; } = Phase.Start;
        public int CurrentStep { get; private set; }

        /// <summary>Um motor da linha (pedido): palete, estação, rotor do kit, erros e nota.</summary>
        class Run
        {
            public int index;
            public W22OrderSpec spec;
            public GameObject pallet;
            public Transform station;
            public W22Turntable turntable;
            public BoxCollider kitArea, screwArea, palletBase;
            public TextMeshPro label;
            public W22Part rotor;
            /// <summary>Peças do kit do pedido (do 2º motor em diante). Os parafusos não entram: nascem e somem com a montagem.</summary>
            public readonly List<W22Part> kit = new List<W22Part>();
            public float startTime = -1f, endTime;
            public int orderErrors, placeErrors;
            public float grade;
            public string verdict, report;
            public int pointsLost;
        }

        readonly List<Run> runs = new List<Run>();
        readonly List<W22Part> undoStack = new List<W22Part>();
        Run run;

        readonly List<W22SnapTarget> orgTargets = new List<W22SnapTarget>();

        // Destaque do lugar da ferramenta na organização (moldura clara pulsando em volta da silhueta).
        Transform toolHint;
        W22SnapTarget toolHintTarget;
        Material toolHintMat;
        static readonly int HintColorId = Shader.PropertyToID("_BaseColor");
        readonly List<W22SnapTarget> asmTargets = new List<W22SnapTarget>();
        readonly Dictionary<string, W22Part> templates = new Dictionary<string, W22Part>();
        readonly Dictionary<string, Material> paintCache = new Dictionary<string, Material>();
        readonly Dictionary<W22Part, GameObject> ghosts = new Dictionary<W22Part, GameObject>();
        readonly Dictionary<W22Part, float> fallTimers = new Dictionary<W22Part, float>();
        readonly List<W22Part> scratch = new List<W22Part>();

        GameObject stationTemplate;
        Quaternion palletRotation;
        float elapsed;
        bool timerRunning, stepCompleting;
        int restartEpoch; // sobe a cada reinício do motor atual: avisos de "etapa concluída" antigos não valem mais
        int orderErrors, placeErrors, inspectionPointsLost;
        AudioSource audioSource;
        AudioClip okClip, errClip, stepClip;

        static readonly Dictionary<string, string> PartNames = new Dictionary<string, string>
        {
            { "P01", "Rotor com eixo" }, { "P02", "Rolamento dianteiro 6308-ZZ" }, { "P03", "Rolamento traseiro 6207-ZZ" },
            { "P05", "Tampa traseira" }, { "P06", "Tampa dianteira" }, { "P06F", "Tampa dianteira com flange FF-265" },
            { "P07", "Ventilador" }, { "P08", "Tampa defletora" }, { "P09", "Base da caixa de ligação" },
            { "P10", "Tampa da caixa de ligação" }, { "P11", "Chaveta" }, { "P12", "Parafuso" },
        };

        static string NameOf(string id) => PartNames.TryGetValue(id, out var n) ? n : id;
        int ShiftCount => Mathf.Max(1, config.ordersPerShift);
        bool Assembling => CurrentPhase == Phase.Assembly || CurrentPhase == Phase.ReadyToShip;

        /// <summary>Só dá para reiniciar o motor atual durante a montagem (etapas 1 a 7 e motor pronto para enviar).</summary>
        public bool CanRestartCurrentMotor => Assembling && run != null;

        // ================================================================ início
        void Start()
        {
            // Física no ritmo do Quest (72 Hz) e mais estável para pilhas de peças (caixa e kit).
            Time.fixedDeltaTime = 1f / 72f;
            Physics.defaultSolverIterations = Mathf.Max(Physics.defaultSolverIterations, 10);
            Physics.defaultSolverVelocityIterations = Mathf.Max(Physics.defaultSolverVelocityIterations, 4);
            Physics.defaultMaxDepenetrationVelocity = 1.5f;

            // Modelo do palete da estação, guardado antes de qualquer encaixe (cada pedido novo é uma cópia).
            var hidden = new GameObject("Modelos_Runtime").transform;
            hidden.SetParent(transform, false);
            hidden.gameObject.SetActive(false);
            if (stationPallet != null)
            {
                palletRotation = stationPallet.transform.rotation;
                stationTemplate = Instantiate(stationPallet, hidden);
                stationTemplate.name = "Modelo_Palete";
            }
            if (kitTemplates != null)
                foreach (var p in kitTemplates.GetComponentsInChildren<W22Part>(true))
                    if (!templates.ContainsKey(p.partId)) templates[p.partId] = p;

            foreach (var p in W22Part.All)
            {
                p.Bind(this);
                p.Body.isKinematic = false; // peças com física desde o início (reagem ao serem tocadas)
                p.SetState(W22PartState.None);
                if (p.Grab != null) p.Grab.enabled = false;
                var tool = p.GetComponent<W22Tool>();
                if (tool != null) tool.Bind(this);
            }
            if (shuffleCrate) DropIntoCrate();
            BringToolsWithinReach();
            if (GetComponent<W22Locomotion>() == null) gameObject.AddComponent<W22Locomotion>();
            BuildAudio();

            // 1º pedido: já está na estação; as peças são as da bancada.
            if (stationPallet != null)
            {
                run = NewRun(0, stationPallet);
                foreach (var p in W22Part.All)
                    if (p.partId == "P01") { run.rotor = p; break; }
                ApplyOrder(run);
                foreach (var p in W22Part.All) if (!p.isDistractor && !p.IsTool) Repaint(p.gameObject, run.spec);
                if (run.turntable != null) run.turntable.SetInteractable(false);
            }
            CacheTargets();

            var cam = Camera.main;
            ui.Build(cam != null ? cam.transform : null);
            var menu = GetComponent<W22Menu>();
            if (menu == null) menu = gameObject.AddComponent<W22Menu>();
            menu.Init(this, ui, GetComponent<W22Locomotion>());
            ui.ShowPanel("Montagem do Motor WEG W22", null,
                "<b>1. Organize a bancada</b> (médio e difícil; no fácil ela já vem pronta): leve cada peça da caixa amarela e a parafusadeira para a sua silhueta na bancada. Os parafusos não: eles aparecem sozinhos na montagem.\n\n" +
                "<b>2. Linha de produção:</b> monte o motor na estação da esteira, atrás de você, levando cada peça para perto do lugar: a prévia <color=#3BE65A>verde</color> mostra onde ela vai e, quase lá, ela encaixa sozinha (ou solte com a prévia verde). Gire a mesa pelas manoplas amarelas. Os parafusos aparecem ao encaixar cada peça: encoste a ponta da <b>parafusadeira</b> num deles para apertar todos (no difícil, segure o botão lateral). Errou? Aperte <b>VOLTAR</b> no console. No fim, aperte <b>ENVIAR MOTOR</b>.\n" +
                "<color=#3BE65A>verde</color> correto · <color=#FFD21A>amarela</color> fora de ordem · <color=#F2261A>vermelha</color> errado · <color=#33BFFF>azul</color> falta apertar\n\n" +
                "Gatilho (indicador): pegar (rotor: dá para usar as duas mãos). Botão lateral (grip): ligar a parafusadeira. Ande e vire com o próprio corpo. Segurando uma peça, o analógico daquela mão aproxima/afasta (frente/trás) e gira (lados); com o botão lateral apertado, tomba a peça. Segure o botão Meta (ou ☰) para reposicionar a oficina onde você está.\n\n" +
                "<b>Sala real:</b> com o Space Setup do Quest feito, a oficina se ajusta ao espaço livre do seu ambiente.",
                "Escolher nível", ChooseDifficulty);
            RefreshHud();
        }

        void Update()
        {
            bool paused = config.pauseTimerOnPanel && ui.Blocking;
            if (timerRunning && !paused) elapsed += Time.deltaTime;
            UpdateGhosts();
            UpdateRecovery(Time.deltaTime);
            UpdateToolHint();
            RefreshHud();
        }

        void OnDestroy()
        {
            if (toolHintMat != null) Destroy(toolHintMat);
        }

        // ================================================================ pedidos
        Run NewRun(int index, GameObject pallet)
        {
            var r = new Run { index = index, spec = config.GetOrder(index), pallet = pallet };
            r.turntable = pallet.GetComponentInChildren<W22Turntable>(true);
            r.station = r.turntable != null ? r.turntable.transform : pallet.transform;
            r.kitArea = FindDeep(pallet.transform, "Kit_Area")?.GetComponent<BoxCollider>();
            r.screwArea = FindDeep(pallet.transform, "Kit_Parafusos")?.GetComponent<BoxCollider>();
            r.palletBase = FindDeep(pallet.transform, "Base_Palete")?.GetComponent<BoxCollider>();
            r.label = FindDeep(pallet.transform, "Etiqueta_Pedido")?.GetComponent<TextMeshPro>();
            runs.Add(r);
            return r;
        }

        /// <summary>Forma construtiva (pontos de encaixe da variante), pintura e etiqueta do pedido.</summary>
        void ApplyOrder(Run r)
        {
            foreach (var v in r.pallet.GetComponentsInChildren<W22VariantOnly>(true))
                v.gameObject.SetActive(v.mounting == r.spec.mounting);
            Repaint(r.pallet, r.spec);
            if (r.label != null)
                r.label.text = $"PEDIDO {r.index + 1}/{ShiftCount}\n<size=70%>{r.spec.code} · {r.spec.paintName}</size>";
        }

        Material PaintFor(W22OrderSpec spec)
        {
            var baseMat = config.paintMaterial;
            if (baseMat == null) return null;
            var c = baseMat.HasProperty("_BaseColor") ? baseMat.GetColor("_BaseColor") : baseMat.color;
            if (Mathf.Abs(c.r - spec.paint.r) + Mathf.Abs(c.g - spec.paint.g) + Mathf.Abs(c.b - spec.paint.b) < 0.02f) return baseMat;
            if (paintCache.TryGetValue(spec.paintName, out var m) && m != null) return m;
            m = new Material(baseMat) { name = $"WEG_Pintura_{spec.paintName}" };
            m.SetColor("_BaseColor", spec.paint);
            m.SetColor("_Color", spec.paint);
            paintCache[spec.paintName] = m;
            return m;
        }

        void Repaint(GameObject root, W22OrderSpec spec)
        {
            var mat = PaintFor(spec);
            if (mat == null || mat == config.paintMaterial) return;
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                var mats = r.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < mats.Length; i++)
                    if (mats[i] == config.paintMaterial) { mats[i] = mat; changed = true; }
                if (changed) r.sharedMaterials = mats;
            }
        }

        // ================================================================ fases
        void ChooseDifficulty()
        {
            ui.ShowChoice("Escolha o nível",
                W22Assist.Describe(W22Difficulty.Facil) + "\n\n" + W22Assist.Describe(W22Difficulty.Medio) + "\n\n" + W22Assist.Describe(W22Difficulty.Dificil),
                new[] { "Fácil", "Médio", "Difícil" }, i =>
                {
                    W22Assist.Level = (W22Difficulty)i;
                    ApplyDifficulty();
                    if (W22Assist.Organization) BeginOrganization();
                    else AutoOrganize();
                });
        }

        void ApplyDifficulty()
        {
            foreach (var p in W22Part.All)
            {
                var tool = p.GetComponent<W22Tool>();
                if (tool != null) tool.reach = W22Assist.ToolReach;
            }
            // Peças soltas (caixa e bancada) param onde estão quando a física não ajuda.
            if (W22Assist.FloatOnRelease) FreezeLooseParts();
        }

        void FreezeLooseParts()
        {
            foreach (var p in W22Part.All)
            {
                if (p.current != null || p.IsHeld || p.shipped) continue;
                p.Body.linearVelocity = Vector3.zero;
                p.Body.angularVelocity = Vector3.zero;
                p.Body.isKinematic = true;
            }
        }

        /// <summary>Fácil: a bancada já vem organizada (cada peça e ferramenta na sua silhueta).</summary>
        void AutoOrganize()
        {
            CurrentPhase = Phase.Organization;
            foreach (var p in W22Part.All) if (p.Grab != null) p.Grab.enabled = true;
            CacheTargets();
            foreach (var t in orgTargets)
            {
                if (t.occupant != null) continue;
                foreach (var p in W22Part.All)
                {
                    if (p.partId != t.partId || p.current != null || p.shipped || p.IsHeld) continue;
                    p.AttachTo(t, 0f);
                    break;
                }
            }
            BeginAssembly();
        }

        void BeginOrganization()
        {
            CurrentPhase = Phase.Organization;
            foreach (var p in W22Part.All) if (p.Grab != null) p.Grab.enabled = true;
            BuildToolHint();
            RefreshHud();
        }

        /// <summary>
        /// A silhueta da ferramenta fica deitada no fundo da bancada e é difícil de achar. Uma moldura clara, pulsando,
        /// marca o lugar enquanto a ferramenta não estiver nele. Só quatro barras sem colisor (não atrapalham pegar nada).
        /// </summary>
        void BuildToolHint()
        {
            if (toolHint != null) return;
            CacheTargets();
            W22SnapTarget home = null;
            foreach (var part in W22Part.All)
            {
                if (part == null || !part.IsTool) continue;
                foreach (var t in orgTargets)
                    if (t.partId == part.partId) { home = t; break; }
                if (home != null) break;
            }
            if (home == null) return;

            // Forma da ferramenta (a mesma malha da silhueta do gerador) e material sem iluminação da silhueta.
            W22Part tool = null;
            foreach (var part in W22Part.All)
                if (part != null && part.IsTool && part.partId == home.partId) { tool = part; break; }
            if (tool == null) return;
            var lod = tool.transform.Find("LOD0");
            var filter = lod != null ? lod.GetComponent<MeshFilter>() : tool.GetComponentInChildren<MeshFilter>();
            if (filter == null || filter.sharedMesh == null) return;
            var mesh = filter.sharedMesh;

            var holder = home.transform.parent != null ? home.transform.parent : home.transform;
            Material src = null;
            foreach (var r in holder.GetComponentsInChildren<Renderer>())
                if (r.sharedMaterial != null && r.sharedMaterial.name.Contains("Silhouette")) { src = r.sharedMaterial; break; }
            if (src == null) { Debug.LogWarning("[W22] Destaque da ferramenta: material da silhueta não encontrado."); return; }

            toolHintTarget = home;
            toolHintMat = new Material(src) { name = "WEG_Destaque_Ferramenta" };
            toolHint = new GameObject("Destaque_Ferramenta").transform;

            // Contorno achatado da ferramenta, na pose do ponto de encaixe (mesma conta do gerador: 0,5 mm atrás do dorso da ferramenta).
            var rot = home.transform.rotation;
            var plate = new GameObject("Contorno");
            plate.transform.SetParent(toolHint, false);
            plate.transform.SetPositionAndRotation(home.transform.position + rot * new Vector3(0f, 0f, mesh.bounds.max.z + 0.0005f), rot);
            plate.transform.localScale = new Vector3(1.06f, 1.03f, 0.004f);
            plate.AddComponent<MeshFilter>().sharedMesh = mesh;
            var pr = plate.AddComponent<MeshRenderer>();
            var mats = new Material[mesh.subMeshCount];
            for (int i = 0; i < mats.Length; i++) mats[i] = toolHintMat;
            pr.sharedMaterials = mats;
            pr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            pr.receiveShadows = false;

            // Apoia o contorno no tampo da bancada (6 mm acima, para ficar sobre a silhueta original sem brigar com ela).
            float top = BenchTop(new Vector3(home.transform.position.x, 2f, home.transform.position.z));
            var pb = pr.bounds;
            if (!float.IsNaN(top)) plate.transform.position += Vector3.up * (top + 0.006f - pb.min.y);
            pb = pr.bounds;

            // Moldura em volta do contorno, para ser vista de longe.
            const float margin = 0.035f, width = 0.012f, height = 0.004f;
            float y = pb.max.y + 0.002f;
            float ex = pb.extents.x + margin, ez = pb.extents.z + margin;
            var c = pb.center;
            HintBar(new Vector3(c.x, y, c.z + ez), new Vector3(2f * ex + width, height, width));
            HintBar(new Vector3(c.x, y, c.z - ez), new Vector3(2f * ex + width, height, width));
            HintBar(new Vector3(c.x + ex, y, c.z), new Vector3(width, height, 2f * ez));
            HintBar(new Vector3(c.x - ex, y, c.z), new Vector3(width, height, 2f * ez));
            toolHint.gameObject.SetActive(false); // UpdateToolHint liga no próximo quadro

            if (Debug.isDebugBuild)
            {
                var sb = new StringBuilder();
                foreach (var r in holder.GetComponentsInChildren<Renderer>())
                    sb.Append("\n   ").Append(r.name).Append(" centro=").Append(r.bounds.center.ToString("F3")).Append(" tamanho=").Append(r.bounds.size.ToString("F3"))
                      .Append(" estatico=").Append(r.isPartOfStaticBatch).Append(" ativo=").Append(r.enabled && r.gameObject.activeInHierarchy);
                Debug.Log($"[W22] Destaque da ferramenta: encaixe={home.transform.position.ToString("F3")} euler={rot.eulerAngles.ToString("F0")} mesa={top:F3} " +
                          $"ferramenta={tool.transform.position.ToString("F3")} contorno novo: centro={pb.center.ToString("F3")} tamanho={pb.size.ToString("F3")}. Silhueta original:{sb}");
            }
        }

        void HintBar(Vector3 pos, Vector3 size)
        {
            var bar = GameObject.CreatePrimitive(PrimitiveType.Cube);
            bar.name = "Barra";
            var col = bar.GetComponent<Collider>();
            if (col != null) Destroy(col);
            bar.transform.SetParent(toolHint, false);
            bar.transform.position = pos;
            bar.transform.localScale = size;
            var r = bar.GetComponent<Renderer>();
            r.sharedMaterial = toolHintMat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
        }

        /// <summary>Moldura visível só na organização e enquanto a ferramenta não está no lugar; pulsa para chamar a atenção.</summary>
        void UpdateToolHint()
        {
            if (toolHint == null) return;
            bool show = CurrentPhase == Phase.Organization && toolHintTarget != null && !toolHintTarget.IsCorrectlyOccupied;
            if (toolHint.gameObject.activeSelf != show) toolHint.gameObject.SetActive(show);
            if (!show) return;
            float k = 0.55f + 0.45f * Mathf.PingPong(Time.time * 1.2f, 1f);
            toolHintMat.SetColor(HintColorId, new Color(0.55f * k, 0.95f * k, k, 1f)); // azul-claro: o mesmo tom da prévia de encaixe
        }

        void BeginAssembly()
        {
            var info = config.GetStep(1);
            Play(stepClip);
            CurrentPhase = Phase.Assembly;
            CurrentStep = 1;
            foreach (var p in W22Part.All) if (p.state == W22PartState.Correct) p.SetState(W22PartState.None);
            StartAssembly(run);
            ui.ShowPanel(W22Assist.Organization ? "Organização concluída!" : "Bancada pronta!", null,
                (W22Assist.Organization ? "Ferramentas no painel e peças na bancada." : "No nível fácil a bancada já vem organizada.") + "\n\nAgora vire-se para a <b>estação da linha</b> (é só se virar) e monte o 1º motor, etapa por etapa. " +
                "Gire a mesa pelas manoplas amarelas para alcançar o lado traseiro. Ao terminar, aperte <b>ENVIAR MOTOR</b> no console.\n\n" +
                $"<b>Etapa 1 · {info?.title}</b>\n{info?.action}\n\n" +
                // Aqui e não no painel inicial: aquele já enche a caixa de texto (22 px no mínimo); este cabe com a frase a 28 px.
                "Aperte A e B juntos (controle direito) para abrir o menu: reiniciar a montagem e ligar o teletransporte.",
                "Começar montagem", null);
        }

        void StartAssembly(Run r)
        {
            run = r;
            CurrentPhase = Phase.Assembly;
            CurrentStep = 1;
            stepCompleting = false;
            r.startTime = elapsed;
            undoStack.Clear();
            if (r.turntable != null) r.turntable.SetInteractable(true);
            if (dispatchButton != null) dispatchButton.SetReady(false);
            CacheTargets();
            Reevaluate();
            RefreshHud();
        }

        void CompleteStep()
        {
            if (stepCompleting) return;
            stepCompleting = true;
            var info = config.GetStep(CurrentStep);
            Play(stepClip);
            bool last = CurrentStep >= LastStep();
            int epoch = restartEpoch;
            Action advance = () =>
            {
                if (epoch != restartEpoch) return; // o motor foi reiniciado enquanto o aviso esperava: não avança
                stepCompleting = false;
                foreach (var t in asmTargets)
                    if (t.step == CurrentStep && t.occupant != null) t.occupant.SetState(W22PartState.None);
                if (last) ReadyToShip();
                else
                {
                    CurrentStep++;
                    Reevaluate();
                    if (StepDone(CurrentStep)) CompleteStep(); // etapa seguinte já pronta (montada fora de ordem)
                }
            };
            if (run.index == 0 || config.didacticPanelsEveryMotor)
            {
                var tabs = new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>("Resumo da etapa", info != null ? $"<b>O que foi feito</b>\n{info.action}" : ""),
                    new KeyValuePair<string, string>("Peças envolvidas", info != null ? info.parts : ""),
                    new KeyValuePair<string, string>("Explicação", info != null ? info.explanation : ""),
                };
                ui.ShowPanel($"Etapa {CurrentStep} concluída · {info?.title}", tabs, null, last ? "Concluir montagem" : "Próxima etapa", advance);
            }
            else
            {
                ui.Toast($"Etapa {CurrentStep} concluída · {info?.title}", 2.5f);
                StartCoroutine(After(0.6f, advance));
            }
        }

        void ReadyToShip()
        {
            CurrentPhase = Phase.ReadyToShip;
            if (dispatchButton != null) dispatchButton.SetReady(true);
            ui.Toast("Motor montado! Aperte ENVIAR MOTOR no console da estação.", 5f);
            RefreshHud();
        }

        /// <summary>Chamado pelo botão do console. Com o motor incompleto, pede confirmação.</summary>
        public void RequestDispatch()
        {
            if (!Assembling || ui.Blocking || run == null) return;
            CacheTargets();
            if (CurrentPhase == Phase.ReadyToShip) { Dispatch(); return; }
            Inspect(run, false, out var summary);
            Play(errClip);
            ui.ShowPanel("Enviar o motor agora?", null,
                "A montagem ainda não terminou. A inspeção vai descontar da nota cada item faltando, errado ou solto:\n\n" + summary,
                "Enviar mesmo assim", Dispatch, "Continuar montando", null);
        }

        void Dispatch()
        {
            if (!Assembling) return;
            CurrentPhase = Phase.Shipping;
            if (dispatchButton != null) dispatchButton.SetReady(false);
            CacheTargets();
            run.endTime = elapsed;
            Inspect(run, true, out _);
            FreezeOutgoing(run);
            StartCoroutine(ShipRoutine(run));
            RefreshHud();
        }

        IEnumerator ShipRoutine(Run r)
        {
            if (r.turntable != null) r.turntable.SetInteractable(false);
            ui.Toast($"Motor do pedido {r.index + 1} a caminho da inspeção...", 3f);
            if (line != null && line.inspectionPoint != null)
            {
                yield return line.MoveTo(r.pallet.transform, line.inspectionPoint.position);
                yield return line.Scan(2f);
            }
            bool ok = r.grade >= config.approvedMin;
            if (line != null)
                line.SetScreen($"PEDIDO {r.index + 1} · NOTA {Fmt(r.grade)}\n<size=60%>{r.verdict.ToUpperInvariant()}</size>",
                    ok ? W22ProductionLine.Approved : W22ProductionLine.Rejected);
            Play(ok ? stepClip : errClip);
            bool last = r.index + 1 >= ShiftCount;
            ui.ShowPanel($"Inspeção de qualidade · Pedido {r.index + 1}/{ShiftCount}", null, r.report,
                last ? "Ver resultado do turno" : "Receber próximo pedido", last ? (Action)Finish : NextOrder);
            if (line != null && line.exitPoint != null)
            {
                yield return new WaitForSeconds(0.8f);
                yield return line.MoveTo(r.pallet.transform, line.exitPoint.position);
            }
            if (r.pallet != null) Destroy(r.pallet);
        }

        void NextOrder()
        {
            if (stationTemplate == null || line == null) { Finish(); return; }
            var pallet = Instantiate(stationTemplate);
            pallet.name = $"Palete_Pedido_{run.index + 2}";
            pallet.transform.SetPositionAndRotation(line.entrancePoint.position, palletRotation);
            var r = NewRun(run.index + 1, pallet);
            ApplyOrder(r);
            run = r;
            CacheTargets();
            if (r.turntable != null) r.turntable.SetInteractable(false);
            ui.Toast($"Recebendo pedido {r.index + 1}/{ShiftCount} pela esteira...", 4f);
            StartCoroutine(ArriveRoutine(r));
        }

        IEnumerator ArriveRoutine(Run r)
        {
            yield return line.MoveTo(r.pallet.transform, line.stationPoint.position);
            yield return new WaitForFixedUpdate();
            if (line != null) line.SetScreen("LINHA W22\n<size=60%>aguardando motor</size>", W22ProductionLine.Neutral);
            SpawnKit(r);
            string mount = r.spec.mounting == W22Mounting.B35T
                ? "Pés + <b>flange FF-265</b> na tampa dianteira (forma construtiva B35T). Use a tampa com flange e fixe-a pelos 4 parafusos da face da flange."
                : "Pés e caixa de ligação no topo (forma construtiva B3T), com a tampa dianteira padrão.";
            ui.ShowPanel($"Pedido {r.index + 1} de {ShiftCount} · {r.spec.code}", null,
                $"<b>Montagem:</b> {mount}\n<b>Pintura:</b> {r.spec.paintName}" + (string.IsNullOrEmpty(r.spec.notes) ? "" : $"\n{r.spec.notes}") +
                "\n\nO kit chegou na caixa do palete. Os parafusos aparecem sozinhos ao encaixar cada peça.\n\n" +
                "Monte etapa por etapa e aperte <b>ENVIAR MOTOR</b> quando terminar.",
                "Começar", () => StartAssembly(r));
        }

        void Finish()
        {
            CurrentPhase = Phase.Result;
            timerRunning = false;
            foreach (var p in W22Part.All) if (p.Grab != null) p.Grab.enabled = false;
            int score = Score();
            float sum = 0f;
            int done = 0;
            var sb = new StringBuilder();
            foreach (var r in runs)
            {
                if (r.verdict == null) continue;
                sum += r.grade;
                done++;
                sb.AppendLine($"Pedido {r.index + 1} · {r.spec.code} · {r.spec.paintName}: <b>{Fmt(r.grade)}</b> ({r.verdict})");
            }
            float avg = done > 0 ? sum / done : 0f;
            int m = Mathf.FloorToInt(elapsed / 60f), s = Mathf.FloorToInt(elapsed % 60f);
            ui.ShowPanel("Turno concluído!", null,
                $"<size=120%><b>{config.Classify(score)}</b></size> · nota média <b>{Fmt(avg)}</b>\n\n" + sb +
                $"\nTempo total: <b>{m:00}:{s:00}</b> · Erros de ordem: <b>{orderErrors}</b> · Erros de local: <b>{placeErrors}</b>\n" +
                $"Pontuação: <b>{score}</b> de {config.initialScore}",
                "Reiniciar", Restart);
            Play(stepClip);
        }

        void Restart()
        {
            var scene = SceneManager.GetActiveScene();
            if (scene.buildIndex >= 0) SceneManager.LoadScene(scene.buildIndex);
            else SceneManager.LoadScene(scene.name);
        }

        int LastStep()
        {
            int max = 0;
            foreach (var t in asmTargets) max = Mathf.Max(max, t.step);
            return max;
        }

        // ================================================================ kit do pedido
        void SpawnKit(Run r)
        {
            bool flange = r.spec.mounting == W22Mounting.B35T;
            var ids = new List<string> { "P01", "P02", "P03", "P05", flange ? "P06F" : "P06", "P07", "P08", "P09", "P10", "P11" };
            if (config.kitIncludesWrongVariant) ids.Add(flange ? "P06" : "P06F");
            var distractors = new List<string>();
            foreach (var kv in templates) if (kv.Value.isDistractor) distractors.Add(kv.Key);
            for (int i = 0; i < config.kitDistractors && distractors.Count > 0; i++)
            {
                int k = UnityEngine.Random.Range(0, distractors.Count);
                ids.Add(distractors[k]);
                distractors.RemoveAt(k);
            }

            var kit = r.kit;
            kit.Clear();
            foreach (var id in ids)
            {
                var p = SpawnPart(id, r.spec);
                if (p == null) continue;
                kit.Add(p);
                if (id == "P01") r.rotor = p;
            }
            CacheTargets();
            if (r.kitArea != null) PackInto(kit, r.kitArea);
            if (W22Assist.FloatOnRelease) FreezeLooseParts();
        }

        W22Part SpawnPart(string id, W22OrderSpec spec)
        {
            if (!templates.TryGetValue(id, out var tpl)) return null;
            var go = Instantiate(tpl.gameObject);
            go.name = tpl.gameObject.name;
            if (!go.activeSelf) go.SetActive(true);
            var p = go.GetComponent<W22Part>();
            if (!p.isDistractor) Repaint(go, spec);
            p.Bind(this);
            p.SetState(W22PartState.None);
            if (p.Grab != null) p.Grab.enabled = true;
            return p;
        }

        /// <summary>
        /// Arruma as peças deitadas na posição de repouso, lado a lado em fileiras (e em camadas se faltar espaço),
        /// já apoiadas: nada cai de altura nem nasce sobreposto, então a pilha não "explode".
        /// A ordem é sorteada a cada partida (RF01: peças misturadas).
        /// </summary>
        void PackInto(List<W22Part> list, BoxCollider area)
        {
            var center = area.transform.TransformPoint(area.center);
            var size = Vector3.Scale(area.size, area.transform.lossyScale);
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = UnityEngine.Random.Range(0, i + 1);
                var tmp = list[i]; list[i] = list[j]; list[j] = tmp;
            }
            const float gap = 0.012f;
            float x0 = center.x - size.x * 0.5f, z0 = center.z - size.z * 0.5f;
            float cx = x0, cz = z0, rowDepth = 0f, layerY = center.y - size.y * 0.5f, layerTop = layerY;
            foreach (var p in list)
            {
                var rot = Quaternion.Euler(0, UnityEngine.Random.Range(-6f, 6f), 0) * RestRotation(p);
                var b = RotatedBounds(p, rot);
                if (cx + b.size.x > x0 + size.x + 0.001f) { cx = x0; cz += rowDepth + gap; rowDepth = 0f; }
                if (cz + b.size.z > z0 + size.z + 0.001f)
                {
                    cx = x0; cz = z0; rowDepth = 0f;
                    layerY = layerTop + 0.005f;
                }
                var pos = new Vector3(cx + b.size.x * 0.5f - b.center.x, layerY - b.min.y + 0.003f, cz + b.size.z * 0.5f - b.center.z);
                p.PlaceAt(pos, rot);
                layerTop = Mathf.Max(layerTop, layerY + b.size.y);
                cx += b.size.x + gap;
                rowDepth = Mathf.Max(rowDepth, b.size.z);
            }
        }

        /// <summary>Pose de repouso: peças redondas deitadas (eixo para cima), rotor deitado ao longo de X.</summary>
        static Quaternion RestRotation(W22Part p)
        {
            switch (p.partId)
            {
                case "P01": return Quaternion.Euler(0, 90f, 0);
                case "P09": case "P10": case "P11": return Quaternion.identity;
                default: return p.IsTool ? Quaternion.Euler(90f, 0, 0) : Quaternion.Euler(-90f, 0, 0);
            }
        }

        /// <summary>Caixa envolvente (em torno do pivô) da malha de colisão da peça na rotação dada.</summary>
        static Bounds RotatedBounds(W22Part p, Quaternion rot)
        {
            Bounds local;
            var mc = p.GetComponent<MeshCollider>();
            var bc = p.GetComponent<BoxCollider>();
            if (mc != null && mc.sharedMesh != null) local = mc.sharedMesh.bounds;
            else if (bc != null) local = new Bounds(bc.center, bc.size);
            else local = new Bounds(Vector3.zero, Vector3.one * 0.05f);
            var min = Vector3.one * float.MaxValue;
            var max = Vector3.one * float.MinValue;
            for (int i = 0; i < 8; i++)
            {
                var c = new Vector3((i & 1) == 0 ? local.min.x : local.max.x, (i & 2) == 0 ? local.min.y : local.max.y, (i & 4) == 0 ? local.min.z : local.max.z);
                var r = rot * c;
                min = Vector3.Min(min, r);
                max = Vector3.Max(max, r);
            }
            var bounds = new Bounds();
            bounds.SetMinMax(min, max);
            return bounds;
        }

        /// <summary>
        /// Peças no motor e soltas sobre o palete (sobras do kit) seguem com ele para a inspeção e a expedição.
        /// </summary>
        void FreezeOutgoing(Run r)
        {
            scratch.Clear();
            scratch.AddRange(W22Part.All);
            Bounds pallet = r.palletBase != null ? r.palletBase.bounds : new Bounds(r.pallet.transform.position, Vector3.one);
            pallet.Expand(new Vector3(0.02f, 0.9f, 0.02f));
            foreach (var p in scratch)
            {
                if (p.IsHeld) continue;
                bool onMotor = p.transform.IsChildOf(r.pallet.transform);
                bool onPallet = !onMotor && p.current == null && pallet.Contains(p.WorldCenter);
                if (!onMotor && !onPallet) continue;
                if (onPallet)
                {
                    p.Body.isKinematic = true;
                    p.transform.SetParent(r.pallet.transform, true);
                }
                p.shipped = true;
                p.SetState(W22PartState.None);
                if (p.Grab != null) p.Grab.enabled = false;
            }
            ClearGhosts();
        }

        // ================================================================ inspeção e nota
        /// <summary>Confere cada ponto de encaixe do pedido. commit = registra a nota do motor.</summary>
        float Inspect(Run r, bool commit, out string summary)
        {
            int missingParts = 0, wrongParts = 0, missingScrews = 0, looseScrews = 0;
            var missingNames = new List<string>();
            var wrongNames = new List<string>();
            bool rotorMounted = r.rotor != null && r.rotor.transform.IsChildOf(r.station);
            foreach (var t in asmTargets)
            {
                bool onLooseRotor = r.rotor != null && !rotorMounted && t.transform.IsChildOf(r.rotor.transform);
                var occ = onLooseRotor ? null : t.occupant;
                if (t.requiresTightening)
                {
                    if (occ == null) missingScrews++;
                    else if (occ.partId != t.partId) wrongParts++;
                    else if (!occ.tight) looseScrews++;
                }
                else if (occ == null) { missingParts++; missingNames.Add(NameOf(t.partId)); }
                else if (occ.partId != t.partId) { wrongParts++; wrongNames.Add($"{NameOf(occ.partId)} no lugar de: {NameOf(t.partId)}"); }
            }

            float g = 10f;
            g -= (missingParts + wrongParts) * config.gradeMissingPart;
            g -= missingScrews * config.gradeMissingScrew + looseScrews * config.gradeLooseScrew;
            g -= r.orderErrors * config.gradeOrderError + r.placeErrors * config.gradePlaceError;
            float time = (commit ? r.endTime : elapsed) - Mathf.Max(0f, r.startTime);
            float over = time - config.motorReferenceTime;
            float timeLoss = over > 0f ? Mathf.Floor(over / 10f) * config.gradeTimePenaltyPer10s : 0f;
            g -= timeLoss;
            g = Mathf.Clamp(Mathf.Round(g * 10f) / 10f, 0f, 10f);

            var sb = new StringBuilder();
            if (missingParts + wrongParts + missingScrews + looseScrews == 0) sb.AppendLine("<color=#3BE65A>Todas as peças no lugar e todos os parafusos apertados.</color>");
            if (missingNames.Count > 0) sb.AppendLine($"<color=#F2261A>Faltando:</color> {string.Join(", ", missingNames)}");
            if (wrongNames.Count > 0) sb.AppendLine($"<color=#F2261A>Peça errada:</color> {string.Join("; ", wrongNames)}");
            if (missingScrews > 0) sb.AppendLine($"<color=#F2261A>Parafusos faltando:</color> {missingScrews}");
            if (looseScrews > 0) sb.AppendLine($"<color=#33BFFF>Parafusos sem aperto:</color> {looseScrews}");
            summary = sb.ToString();
            if (!commit) return g;

            int tm = Mathf.FloorToInt(time / 60f), ts = Mathf.FloorToInt(time % 60f);
            r.grade = g;
            r.verdict = config.GradeVerdict(g);
            r.pointsLost = (missingParts + wrongParts) * config.locationErrorPenalty + (missingScrews + looseScrews) * config.orderErrorPenalty;
            inspectionPointsLost += r.pointsLost;
            bool ok = g >= config.approvedMin;
            r.report =
                $"<size=130%><b>Nota {Fmt(g)}</b></size>  <color={(ok ? "#3BE65A" : "#F2261A")}>{r.verdict}</color>\n" +
                $"{r.spec.code} · {r.spec.paintName}\n\n" + summary +
                $"Tentativas fora de ordem: {r.orderErrors} · em local errado: {r.placeErrors}\n" +
                $"Tempo de montagem: {tm:00}:{ts:00}" + (timeLoss > 0f ? $" (−{Fmt(timeLoss)} acima de {Mathf.RoundToInt(config.motorReferenceTime / 60f)} min)" : "");
            return g;
        }

        static string Fmt(float v) => v.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',');

        // ================================================================ eventos das peças
        public void OnPartGrabbed(W22Part p)
        {
            if (!timerRunning && CurrentPhase != Phase.Result) timerRunning = true; // começa no primeiro contato
            CacheTargets();
            bool fromAssembly = p.current != null && p.current.assembly;
            if (fromAssembly) RemoveScrewsFor(p.partId);
            if (fromAssembly && CurrentPhase == Phase.ReadyToShip)
            {
                // Tirou uma peça do motor pronto: volta à montagem.
                CurrentPhase = Phase.Assembly;
                if (dispatchButton != null) dispatchButton.SetReady(false);
            }
            autoSnapArmed.Remove(p);
            p.Body.interpolation = RigidbodyInterpolation.Interpolate; // movimento suave na mão
            if (p.current != null) p.current.occupant = null;
            p.current = null;
            p.tight = false;
            p.tightenProgress = 0f;
            p.SetState(W22PartState.None);
            fallTimers.Remove(p);
            Reevaluate();
        }

        public void OnPartReleased(W22Part p, IXRSelectInteractor interactor)
        {
            HideGhost(p);
            CacheTargets();
            var list = Assembling ? asmTargets : CurrentPhase == Phase.Organization ? orgTargets : null;
            var target = list != null ? FindTarget(p, list) : null;
            if (target == null && Assembling)
            {
                // Na montagem, a peça pode voltar à própria silhueta da bancada (sem cor e sem penalidade).
                var park = FindTarget(p, orgTargets);
                if (park != null && park.partId == p.partId)
                {
                    p.AttachTo(park, config.snapAnimTime);
                    p.SetState(W22PartState.None);
                    Reevaluate();
                    return;
                }
            }
            if (target == null)
            {
                ReleaseLoose(p); // fácil/médio: fica parada onde soltou (fora de estruturas)
                p.SetState(W22PartState.None);
                Reevaluate();
                return;
            }

            // Difícil: precisa estar do lado certo; fácil/médio: encaixa já alinhada.
            if (W22Assist.RequireOrientation && target.assembly && target.partId == p.partId && !target.OrientationOk(p.transform.rotation, config.orientationTolerance))
            {
                ReleaseLoose(p);
                CountPlaceError();
                Feedback(W22PartState.WrongPlace, interactor);
                StartCoroutine(FlashWrong(p));
                ui.Toast("Peça virada: gire até a prévia ficar verde e solte de novo.", 2.5f);
                Reevaluate();
                return;
            }
            p.AttachTo(target, config.snapAnimTime);
            if (target.assembly)
            {
                // Peça montada fica travada no motor: sai só pelo botão VOLTAR (sem "explosão" ao puxá-la de dentro da carcaça).
                if (p.Grab != null) p.Grab.enabled = false;
                if (target.partId == p.partId) SpawnScrewsFor(p);
                undoStack.Add(p);
            }
            // Rotor colocado na carcaça passa a ser o rotor deste pedido (os rolamentos e a chaveta vão nele).
            if (target.assembly && p.partId == "P01" && target.transform.IsChildOf(run.station))
            {
                run.rotor = p;
                CacheTargets();
            }
            var state = Evaluate(target);
            // Penalidade uma vez por tentativa de encaixe (seção 7).
            if (state == W22PartState.WrongPlace)
            {
                CountPlaceError();
                if (target.assembly) ui.Toast("Peça no lugar errado: aperte VOLTAR no console para tirá-la.", 3f);
            }
            else if (state == W22PartState.WrongOrder) { orderErrors++; if (run != null) run.orderErrors++; }
            Feedback(state, interactor);
            Reevaluate();

            if (CurrentPhase == Phase.Organization && OrganizationDone()) BeginAssembly();
            else if (CurrentPhase == Phase.Assembly && StepDone(CurrentStep)) CompleteStep();
        }

        /// <summary>
        /// Peça solta sem encaixar: se ela ficou dentro de uma estrutura (parede, bancada, estante...), é empurrada para fora
        /// pela menor saída. Se a saída for para fora da sala, volta ao lugar dela; senão, fica solta (parada ou com gravidade).
        /// </summary>
        void ReleaseLoose(W22Part p)
        {
            p.PushOutOfStructures();
            if (IsOutsideRoom(p.transform.position))
            {
                p.Detach(true);
                Recover(p);
                return;
            }
            p.Detach(!W22Assist.FloatOnRelease);
        }

        /// <summary>Posição fora da sala (passou da parede, do chão ou do teto).</summary>
        static bool IsOutsideRoom(Vector3 pos) =>
            pos.y < -0.3f || pos.y > 3.5f || pos.x < -4.45f || pos.x > 4.45f || pos.z < -5.75f || pos.z > 2.15f;

        void CountPlaceError()
        {
            placeErrors++;
            if (run != null && Assembling) run.placeErrors++;
        }

        W22SnapTarget FindTarget(W22Part p, List<W22SnapTarget> list)
        {
            W22SnapTarget bestMatch = null;
            float dMatch = float.MaxValue;
            var center = p.WorldCenter;
            foreach (var t in list)
            {
                if (t == null || !t.isActiveAndEnabled) continue;
                if (t.occupant != null && t.occupant != p) continue;
                if (t.transform.IsChildOf(p.transform)) continue; // ex.: alvos dos rolamentos no próprio rotor
                float d = Vector3.Distance(center, t.ExpectedCenter(p));
                float reach = Mathf.Max(t.radius, t.assembly ? W22Assist.AssemblyReach : W22Assist.OrganizationReach);
                if (d > reach) continue;
                if (t.partId == p.partId && d < dMatch) { dMatch = d; bestMatch = t; }
            }
            // Só encaixa no lugar daquela peça (nunca de longe nem no lugar de outra).
            return bestMatch;
        }

        /// <summary>Alvos válidos agora: silhuetas (organização) e pontos do motor do pedido atual.</summary>
        void CacheTargets()
        {
            orgTargets.Clear();
            asmTargets.Clear();
            foreach (var t in W22SnapTarget.All)
            {
                if (t == null || !t.isActiveAndEnabled) continue;
                if (!t.assembly) { orgTargets.Add(t); continue; }
                if (run == null) continue;
                if (t.transform.IsChildOf(run.station) || (run.rotor != null && t.transform.IsChildOf(run.rotor.transform)))
                    asmTargets.Add(t);
            }
        }

        // ================================================================ validação
        /// <summary>A peça p, colocada agora em t, estaria fora de ordem? (para a cor da prévia antes de soltar)</summary>
        bool OutOfOrder(W22SnapTarget t)
        {
            if (!t.assembly) return false;
            if (t.step > CurrentStep) return true;
            if (t.step < CurrentStep) return false;
            foreach (var o in asmTargets)
                if (o.step == t.step && o.order < t.order && !o.IsCorrectlyOccupied) return true;
            return false;
        }

        W22PartState Evaluate(W22SnapTarget t)
        {
            var p = t.occupant;
            if (p == null) return W22PartState.None;
            if (p.partId != t.partId) return W22PartState.WrongPlace;
            if (!t.assembly) return W22PartState.Correct;
            if (t.step > CurrentStep) return W22PartState.WrongOrder;
            if (t.step < CurrentStep) return W22PartState.Correct;
            foreach (var o in asmTargets)
                if (o.step == t.step && o.order < t.order && !o.IsCorrectlyOccupied) return W22PartState.WrongOrder;
            return W22PartState.Correct;
        }

        void Reevaluate()
        {
            var list = Assembling ? asmTargets : orgTargets;
            foreach (var t in list)
            {
                if (t.occupant == null) continue;
                var s = Evaluate(t);
                // Verde de etapas anteriores já foi apagado; mantém só o que é da etapa atual ou erro.
                if (s == W22PartState.Correct && t.assembly && t.step < CurrentStep) s = W22PartState.None;
                // Parafuso no lugar certo, na ordem certa, mas ainda solto.
                if (s == W22PartState.Correct && t.requiresTightening && !t.occupant.tight) s = W22PartState.Loose;
                t.occupant.SetState(s);
            }
        }

        IEnumerator FlashWrong(W22Part p)
        {
            p.SetState(W22PartState.WrongPlace);
            yield return new WaitForSeconds(1.5f);
            if (p != null && p.current == null && p.state == W22PartState.WrongPlace) p.SetState(W22PartState.None);
        }

        static IEnumerator After(float seconds, Action a)
        {
            yield return new WaitForSeconds(seconds);
            a?.Invoke();
        }

        static float DistanceToSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            var ab = b - a;
            float t = ab.sqrMagnitude > 1e-8f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab.sqrMagnitude) : 0f;
            return Vector3.Distance(p, a + ab * t);
        }

        // ================================================================ botão VOLTAR
        /// <summary>
        /// Desfaz a última peça montada: ela sai do motor (com os parafusos dela) e volta para a sua silhueta
        /// da bancada, ou para a caixa do kit. Se for o rotor, os rolamentos e a chaveta vão junto.
        /// </summary>
        public void UndoLast()
        {
            if (!Assembling || ui.Blocking || run == null) return;
            W22Part p = null;
            while (undoStack.Count > 0)
            {
                var c = undoStack[undoStack.Count - 1];
                undoStack.RemoveAt(undoStack.Count - 1);
                if (IsMounted(c)) { p = c; break; }
            }
            if (p == null) { ui.Toast("Nada para voltar.", 2f); Play(errClip); return; }

            CacheTargets();
            DismountPart(p);
            var home = SendToBench(p, 0);
            if (CurrentPhase == Phase.ReadyToShip)
            {
                CurrentPhase = Phase.Assembly;
                if (dispatchButton != null) dispatchButton.SetReady(false);
            }
            // Volta para a primeira etapa que ficou incompleta.
            stepCompleting = false;
            CacheTargets();
            int old = CurrentStep;
            for (int s = 1; s <= old; s++)
            {
                CurrentStep = s;
                if (!StepDone(s)) break;
            }
            Reevaluate();
            Play(okClip);
            ui.Toast($"{NameOf(p.partId)} voltou para {(home != null ? "a bancada" : "a caixa")}.", 2.5f);
            RefreshHud();
        }

        // ================================================================ reinício (menu)
        readonly List<W22Part> restartParts = new List<W22Part>();

        /// <summary>A peça está presa a um ponto de montagem do motor (e não saiu junto com um pedido já enviado)?</summary>
        static bool IsMounted(W22Part c) => c != null && !c.shipped && c.current != null && c.current.assembly;

        /// <summary>Folga (m) acima do topo da caixa em que uma peça solta ainda conta como "dentro" dela (peça pairando, ou devolvida por cima).</summary>
        const float AreaTopMargin = 0.3f;

        /// <summary>
        /// O ponto (mundo) está dentro da caixa (BoxCollider, em qualquer rotação) ou logo acima dela?
        /// Serve para achar peças soltas que ficariam sobrepostas ao kit arrumado. Sem alocação.
        /// </summary>
        static bool IsOverArea(BoxCollider area, Vector3 world)
        {
            var l = area.transform.InverseTransformPoint(world) - area.center;
            var h = area.size * 0.5f;
            return Mathf.Abs(l.x) <= h.x && Mathf.Abs(l.z) <= h.z && l.y >= -h.y && l.y <= h.y + AreaTopMargin;
        }

        /// <summary>
        /// Tira a peça do ponto de montagem: remove os parafusos dela e libera o ponto. Os alvos (CacheTargets)
        /// precisam estar atualizados. O destino da peça (bancada ou caixa) fica por conta de quem chama.
        /// </summary>
        void DismountPart(W22Part p)
        {
            RemoveScrewsFor(p.partId);
            p.current.occupant = null;
            p.current = null;
            if (p.Grab != null) p.Grab.enabled = true;
            p.SetState(W22PartState.None);
        }

        /// <summary>
        /// Devolve a peça desmontada à silhueta livre dela na bancada ou, sem silhueta, para cima da caixa
        /// (slot: altura extra, para peças devolvidas na mesma chamada não nascerem no mesmo ponto).
        /// Retorna a silhueta usada (null: caixa).
        /// </summary>
        W22SnapTarget SendToBench(W22Part p, int slot)
        {
            W22SnapTarget home = null;
            foreach (var t in orgTargets) if (t.partId == p.partId && t.occupant == null) { home = t; break; }
            if (home != null) p.AttachTo(home, 0.3f);
            else
            {
                var area = run.kitArea != null ? run.kitArea : crateArea;
                if (area == null) { p.Detach(true); return null; }
                var c = area.transform.TransformPoint(area.center);
                p.PlaceAt(c + Vector3.up * (0.25f + 0.12f * slot), RestRotation(p));
            }
            return home;
        }

        /// <summary>
        /// Menu: reinicia todas as montagens. Recarrega a cena como o botão "Reiniciar" do resultado final (RF16):
        /// pontuação, tempo, pedidos e peças voltam ao início. W22Assist.Level e W22Locomotion.TeleportPreference
        /// são estáticos e sobrevivem à recarga (o nível é escolhido de novo no painel inicial).
        /// </summary>
        public void RestartAll()
        {
            ui.HidePanel();
            Restart();
        }

        /// <summary>
        /// Menu: reinicia só o motor atual. Desmonta tudo que está montado nele (com os parafusos), devolve as peças
        /// ao lugar de origem (silhueta da bancada no 1º motor, caixa do kit nos seguintes) e volta à etapa 1.
        /// Nos motores seguintes, peças soltas de fora do kit que estejam dentro da caixa do kit também são rearrumadas com ele.
        /// Motores já enviados não mudam; cronômetro e pontuação geral continuam. Os erros já cometidos neste motor
        /// continuam valendo, salvo W22GameConfig.restartMotorKeepsPenalties = false. Retorna false (sem efeito)
        /// fora da montagem.
        /// </summary>
        public bool RestartCurrentMotor()
        {
            if (!CanRestartCurrentMotor)
            {
                ui.Toast("Reiniciar o motor atual só funciona durante a montagem.", 3f);
                Play(errClip);
                return false;
            }

            // Avisos de "etapa concluída" que ainda esperam (painel ou 0,6 s) deixam de valer.
            restartEpoch++;
            stepCompleting = false;
            ui.HidePanel();

            // Desmonta do último encaixe para o primeiro (na ordem normal, a chaveta e os rolamentos saem antes do rotor).
            CacheTargets();
            bool fromKit = run.index > 0;
            int slot = 0;
            for (int i = undoStack.Count - 1; i >= 0; i--)
            {
                var p = undoStack[i];
                if (!IsMounted(p)) continue;
                DismountPart(p);
                if (!fromKit || !run.kit.Contains(p)) SendToBench(p, slot++);
            }
            // Passada de segurança: o que ainda ocupa um ponto do motor (fora da pilha) também sai.
            foreach (var t in asmTargets)
            {
                var occ = t.occupant;
                if (occ == null) continue;
                if (t.requiresTightening)
                {
                    t.occupant = null;
                    Destroy(occ.gameObject);
                }
                else if (IsMounted(occ))
                {
                    DismountPart(occ);
                    if (!fromKit || !run.kit.Contains(occ)) SendToBench(occ, slot++);
                }
            }

            // Motor 2 em diante: o kit inteiro volta para a caixa, arrumado de uma vez (PackInto evita sobreposição).
            if (fromKit)
            {
                var area = run.kitArea != null ? run.kitArea : crateArea;
                restartParts.Clear();
                foreach (var k in run.kit)
                {
                    if (k == null || k.shipped || k.IsHeld) continue; // na mão: continua na mão
                    k.Detach(true);
                    restartParts.Add(k);
                }
                // Peças de fora do kit largadas dentro da caixa (ex.: uma distratora da caixa principal) entram na arrumação,
                // senão ficariam sobrepostas ao kit já arrumado. Parafusos (P12) e peças na mão ou presas não contam.
                if (area != null)
                    foreach (var o in W22Part.All)
                    {
                        if (o == null || o.partId == "P12" || o.shipped || o.IsHeld || o.current != null) continue;
                        if (restartParts.Contains(o) || !IsOverArea(area, o.WorldCenter)) continue;
                        restartParts.Add(o);
                    }
                if (area != null && restartParts.Count > 0) PackInto(restartParts, area);
                restartParts.Clear();
                if (W22Assist.FloatOnRelease) FreezeLooseParts();
            }

            CurrentPhase = Phase.Assembly;
            CurrentStep = 1;
            undoStack.Clear();
            autoSnapArmed.Clear();
            if (dispatchButton != null) dispatchButton.SetReady(false);
            CacheTargets();
            Reevaluate();

            // Cronômetro geral (elapsed) e descontos da inspeção (inspectionPointsLost) não são mexidos.
            if (!config.restartMotorKeepsPenalties)
            {
                orderErrors = Mathf.Max(0, orderErrors - run.orderErrors);
                placeErrors = Mathf.Max(0, placeErrors - run.placeErrors);
                run.orderErrors = 0;
                run.placeErrors = 0;
                run.startTime = elapsed;
            }

            Play(okClip);
            ui.Toast("Montagem do motor reiniciada. Volte à etapa 1.", 3f);
            RefreshHud();
            return true;
        }

        // ================================================================ parafusos automáticos
        /// <summary>A peça certa encaixada já recebe os parafusos dela, soltos (azul): falta só apertar.</summary>
        void SpawnScrewsFor(W22Part part)
        {
            foreach (var t in asmTargets)
            {
                if (!t.requiresTightening || t.fixesPartId != part.partId || t.occupant != null) continue;
                var s = SpawnPart("P12", run.spec);
                if (s == null) return;
                if (s.Grab != null) s.Grab.enabled = false; // parafuso não se pega: só se aperta
                s.Body.isKinematic = true;
                s.transform.SetPositionAndRotation(t.transform.position + t.transform.up * 0.06f, t.transform.rotation);
                s.AttachTo(t, 0.25f);
                foreach (var oc in part.Colliders)
                    foreach (var c in s.Colliders) Physics.IgnoreCollision(oc, c, true);
            }
        }

        void RemoveScrewsFor(string partId)
        {
            foreach (var t in asmTargets)
            {
                if (!t.requiresTightening || t.fixesPartId != partId || t.occupant == null) continue;
                var s = t.occupant;
                t.occupant = null;
                Destroy(s.gameObject);
            }
        }

        // ================================================================ aperto com ferramenta
        float hapticTimer;

        /// <summary>Chamado a cada quadro enquanto a ferramenta está na mão com o gatilho apertado.</summary>
        public void TickTool(W22Tool tool, float dt)
        {
            if (CurrentPhase != Phase.Assembly || ui.Blocking) return;
            W22Part screw = null;
            float best = tool.reach;
            var tip = tool.TipWorld;
            foreach (var t in asmTargets)
            {
                var p = t.occupant;
                if (p == null || !t.requiresTightening || p.tight) continue;
                float d = DistanceToSegment(p.transform.position + p.transform.up * 0.004f, tool.BitBase, tip);
                if (d < best) { best = d; screw = p; }
            }
            if (screw == null) { tool.warned = false; return; }

            var holder = tool.Holder;
            if (!tool.canTighten)
            {
                if (!tool.warned) { tool.warned = true; Play(errClip); if (holder != null) holder.SendHapticImpulse(0.6f, 0.15f); ui.Toast("Esta ferramenta não serve para este parafuso.", 2f); }
                return;
            }
            if (screw.partId != screw.current.partId || Evaluate(screw.current) != W22PartState.Correct)
            {
                // Parafuso de uma etapa que ainda não chegou.
                if (!tool.warned)
                {
                    tool.warned = true;
                    Play(errClip);
                    if (holder != null) holder.SendHapticImpulse(0.6f, 0.15f);
                    ui.Toast("Estes parafusos são de outra etapa: termine a etapa atual primeiro.", 2.5f);
                }
                return;
            }
            tool.tightening = true;

            // Um aperto fixa o grupo todo (os 4 parafusos da tampa, por exemplo), girando juntos.
            var group = screw.current.screwGroup;
            float progress = screw.tightenProgress + dt / Mathf.Max(0.1f, config.tightenTime * W22Assist.TightenTimeScale);
            foreach (var t in asmTargets)
            {
                var s = t.occupant;
                if (s == null || !t.requiresTightening || s.tight) continue;
                if (s != screw && (string.IsNullOrEmpty(group) || t.screwGroup != group || Evaluate(t) != W22PartState.Correct)) continue;
                s.tightenProgress = Mathf.Max(s.tightenProgress, progress);
                s.ApplyScrewPose();
                if (s.tightenProgress >= 1f) { s.tight = true; s.tightenProgress = 1f; s.ApplyScrewPose(); }
            }
            hapticTimer -= dt;
            if (hapticTimer <= 0f && holder != null) { holder.SendHapticImpulse(0.25f, 0.04f); hapticTimer = 0.1f; }
            if (screw.tight)
            {
                Play(okClip);
                if (holder != null) holder.SendHapticImpulse(0.7f, 0.12f);
                Reevaluate();
                if (StepDone(CurrentStep)) CompleteStep();
            }
        }

        bool OrganizationDone()
        {
            foreach (var t in orgTargets) if (!t.IsCorrectlyOccupied) return false;
            return orgTargets.Count > 0;
        }

        bool StepDone(int step)
        {
            bool any = false;
            foreach (var t in asmTargets)
            {
                if (t.step != step) continue;
                any = true;
                if (!t.IsCorrectlyOccupied || Evaluate(t) != W22PartState.Correct) return false;
            }
            // Não conclui com peça errada encaixada em ponto desta etapa.
            return any;
        }

        // ================================================================ pontuação e HUD
        int Score()
        {
            int s = config.initialScore - orderErrors * config.orderErrorPenalty - placeErrors * config.locationErrorPenalty - inspectionPointsLost;
            float reference = config.referenceTime * Mathf.Max(1, runs.Count);
            if (elapsed > reference) s -= Mathf.FloorToInt((elapsed - reference) / config.timePenaltyInterval);
            return Mathf.Max(0, s);
        }

        int hudKey = int.MinValue;
        int hudSig = -1;
        string hudStep = "";

        void RefreshHud()
        {
            int ok = 0, sig = 0;
            if (CurrentPhase == Phase.Organization)
            {
                int i = 0;
                foreach (var t in orgTargets)
                {
                    i++;
                    if (t.IsCorrectlyOccupied) ok++;
                    else sig = sig * 31 + i; // quais itens faltam: o texto muda mesmo com a mesma contagem
                }
            }
            int key = ((((int)CurrentPhase * 64 + CurrentStep) * 64 + ok) * 64 + orgTargets.Count) * 16 + (run != null ? run.index : 15);
            if (key != hudKey || sig != hudSig)
            {
                hudKey = key;
                hudSig = sig;
                hudStep = BuildHudStep(ok);
            }
            ui.UpdateHud(elapsed, Score(), hudStep);
        }

        /// <summary>Segunda linha "Falta: Parafusadeira" quando restam 1 ou 2 itens na organização (com mais, só a contagem).</summary>
        string MissingSuffix(int ok)
        {
            int missing = orgTargets.Count - ok;
            if (missing < 1 || missing > 2) return "";
            var sb = new StringBuilder("\nFalta: ");
            bool first = true;
            foreach (var t in orgTargets)
            {
                if (t.IsCorrectlyOccupied) continue;
                if (!first) sb.Append(", ");
                sb.Append(ShortName(t.partId));
                first = false;
            }
            return sb.ToString();
        }

        /// <summary>Nome curto da peça para o HUD ("Parafusadeira com soquete 13 mm" vira "Parafusadeira").</summary>
        static string ShortName(string partId)
        {
            foreach (var p in W22Part.All)
            {
                if (p == null || p.partId != partId) continue;
                var info = p.GetComponent<W22PartInfo>();
                if (info == null || string.IsNullOrEmpty(info.displayName)) break;
                int cut = info.displayName.IndexOf(" com ", StringComparison.Ordinal);
                return cut > 0 ? info.displayName.Substring(0, cut) : info.displayName;
            }
            return partId;
        }

        string BuildHudStep(int ok)
        {
            string step;
            string order = run != null ? $"Pedido {run.index + 1}/{ShiftCount} · " : "";
            switch (CurrentPhase)
            {
                case Phase.Start: step = "Leia as instruções"; break;
                case Phase.Organization:
                    step = $"Organização · {ok}/{orgTargets.Count} itens no lugar{MissingSuffix(ok)}"; break;
                case Phase.Assembly:
                    var info = config.GetStep(CurrentStep);
                    step = $"{order}Etapa {CurrentStep}/{LastStep()} · {info?.title}"; break;
                case Phase.ReadyToShip: step = $"{order}Motor pronto · aperte ENVIAR MOTOR"; break;
                case Phase.Shipping: step = $"{order}Esteira em movimento"; break;
                default: step = "Turno concluído"; break;
            }
            return step;
        }

        // ================================================================ prévia de encaixe (fantasma)
        void UpdateGhosts()
        {
            if (ghostBlock == null) ghostBlock = new MaterialPropertyBlock();
            ghostsUsed.Clear();
            autoSnap.Clear();
            bool org = CurrentPhase == Phase.Organization;
            if (org || Assembling)
            {
                foreach (var p in W22Part.All)
                {
                    // Ferramenta: só tem lugar na organização (na montagem ela é usada, não encaixada).
                    if (!p.IsHeld || (p.IsTool && !org)) continue;
                    var list = org ? orgTargets : asmTargets;
                    var t = FindTarget(p, list);
                    if (t == null && !org)
                    {
                        var park = FindTarget(p, orgTargets);
                        if (park != null && park.partId == p.partId) t = park;
                    }
                    bool near = t != null;
                    bool sideOk = !near || !W22Assist.RequireOrientation || !t.assembly || t.OrientationOk(p.transform.rotation, config.orientationTolerance);
                    bool early = near && OutOfOrder(t); // peça de uma etapa que ainda não chegou

                    // Quase encaixada: vai sozinha (só depois de a peça ter saído de perto do lugar de onde foi pega).
                    float auto = W22Assist.AutoSnap;
                    float d = near ? Vector3.Distance(p.WorldCenter, t.ExpectedCenter(p)) : float.MaxValue;
                    if (d > auto * 2f) autoSnapArmed.Add(p);
                    else if (auto > 0f && d <= auto && sideOk && !early && autoSnapArmed.Contains(p)) autoSnap.Add(p);

                    // A própria peça fica verde quando está no lugar certo (laranja se virada, no difícil).
                    var want = !near ? W22PartState.None : !sideOk ? W22PartState.WrongPlace : early ? W22PartState.WrongOrder : W22PartState.Correct;
                    if (!heldOutline.TryGetValue(p, out var had) || had != want)
                    {
                        heldOutline[p] = want;
                        if (p.Outline != null) p.Outline.Show(want);
                    }

                    // Fácil: mostra o destino mesmo de longe (azul), que fica verde ao chegar perto.
                    var shown = t;
                    if (shown == null && W22Assist.GuideAlways) shown = NearestFree(p, list);
                    if (shown == null || !snapPreview || config.ghostMaterial == null) continue;
                    var ghost = GhostOf(p);
                    if (ghost == null) continue;
                    shown.SnapPose(p, out var pos, out var rot);
                    ghost.transform.SetPositionAndRotation(pos, rot);
                    ghostBlock.SetColor(BaseColorId, !near ? GhostGuide : !sideOk ? GhostWrong : early ? GhostEarly : GhostOk);
                    foreach (var r in GhostRenderers(ghost)) r.SetPropertyBlock(ghostBlock);
                    if (!ghost.activeSelf) ghost.SetActive(true);
                    ghostsUsed.Add(ghost);
                }
            }
            // Esconde só as prévias que deixaram de ser usadas (sem ligar/desligar a cada quadro).
            foreach (var g in ghosts.Values)
                if (g != null && g.activeSelf && !ghostsUsed.Contains(g)) g.SetActive(false);
            // Peças que saíram da mão: tira o verde de "no lugar" (o estado real volta pelo Reevaluate).
            if (heldOutline.Count > 0)
            {
                scratch.Clear();
                foreach (var kv in heldOutline) if (kv.Key == null || !kv.Key.IsHeld) scratch.Add(kv.Key);
                foreach (var p in scratch)
                {
                    heldOutline.Remove(p);
                    if (p != null && p.Outline != null && p.current == null) p.Outline.Show(p.state);
                }
            }
            foreach (var p in autoSnap) ReleaseFromHands(p);
        }

        readonly HashSet<GameObject> ghostsUsed = new HashSet<GameObject>();
        readonly Dictionary<W22Part, W22PartState> heldOutline = new Dictionary<W22Part, W22PartState>();
        readonly Dictionary<GameObject, MeshRenderer[]> ghostRenderers = new Dictionary<GameObject, MeshRenderer[]>();

        MeshRenderer[] GhostRenderers(GameObject g)
        {
            if (!ghostRenderers.TryGetValue(g, out var rs)) ghostRenderers[g] = rs = g.GetComponentsInChildren<MeshRenderer>(true);
            return rs;
        }

        /// <summary>Lugar livre mais próximo para esta peça, sem limite de distância (guia do nível fácil).</summary>
        W22SnapTarget NearestFree(W22Part p, List<W22SnapTarget> list)
        {
            W22SnapTarget best = null;
            float bestD = float.MaxValue;
            var c = p.WorldCenter;
            foreach (var t in list)
            {
                if (t == null || !t.isActiveAndEnabled || t.partId != p.partId) continue;
                if (t.occupant != null && t.occupant != p) continue;
                if (t.transform.IsChildOf(p.transform)) continue;
                float d = (c - t.ExpectedCenter(p)).sqrMagnitude;
                if (d < bestD) { bestD = d; best = t; }
            }
            return best;
        }

        readonly List<W22Part> autoSnap = new List<W22Part>();
        readonly HashSet<W22Part> autoSnapArmed = new HashSet<W22Part>();

        /// <summary>Tira a peça das mãos; o soltar normal (OnPartReleased) faz o encaixe.</summary>
        void ReleaseFromHands(W22Part p)
        {
            autoSnapArmed.Remove(p);
            var grab = p.Grab;
            if (grab == null || grab.interactionManager == null) return;
            var hands = new List<IXRSelectInteractor>(grab.interactorsSelecting);
            foreach (var h in hands)
            {
                if (h is XRBaseInputInteractor input) input.SendHapticImpulse(0.6f, 0.12f);
                grab.interactionManager.SelectExit(h, grab);
            }
        }

        static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        static readonly Color GhostOk = new Color(0.35f, 1f, 0.5f, 0.38f);
        static readonly Color GhostWrong = new Color(1f, 0.55f, 0.15f, 0.38f);
        static readonly Color GhostGuide = new Color(0.3f, 0.7f, 1f, 0.30f);
        static readonly Color GhostEarly = new Color(1f, 0.85f, 0.15f, 0.36f);
        MaterialPropertyBlock ghostBlock;

        GameObject GhostOf(W22Part p)
        {
            if (ghosts.TryGetValue(p, out var g) && g != null) return g;
            MeshFilter src = null;
            foreach (var mf in p.GetComponentsInChildren<MeshFilter>(true))
                if (mf.gameObject.name == "LOD1") { src = mf; break; }
            if (src == null)
                foreach (var mf in p.GetComponentsInChildren<MeshFilter>(true))
                    if (mf.gameObject.name == "LOD0") { src = mf; break; }
            if (src == null) return null;
            g = new GameObject($"Fantasma_{p.partId}");
            g.transform.SetParent(transform, false);
            var child = new GameObject("Malha");
            child.transform.SetParent(g.transform, false);
            child.transform.localPosition = p.transform.InverseTransformPoint(src.transform.position);
            child.transform.localRotation = Quaternion.Inverse(p.transform.rotation) * src.transform.rotation;
            child.AddComponent<MeshFilter>().sharedMesh = src.sharedMesh;
            var mr = child.AddComponent<MeshRenderer>();
            var mats = new Material[src.sharedMesh.subMeshCount];
            for (int i = 0; i < mats.Length; i++) mats[i] = config.ghostMaterial;
            mr.sharedMaterials = mats;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            g.SetActive(false);
            ghosts[p] = g;
            return g;
        }

        void HideGhost(W22Part p)
        {
            if (ghosts.TryGetValue(p, out var g) && g != null) g.SetActive(false);
        }

        void ClearGhosts()
        {
            foreach (var g in ghosts.Values) if (g != null) Destroy(g);
            ghosts.Clear();
        }

        // ================================================================ peças caídas voltam ao lugar
        void UpdateRecovery(float dt)
        {
            if (CurrentPhase == Phase.Start || CurrentPhase == Phase.Result) return;
            scratch.Clear();
            foreach (var p in W22Part.All)
            {
                if (p.shipped || p.current != null || p.IsHeld || p.Body.isKinematic) continue;
                var pos = p.transform.position;
                // Fora da sala (passou da parede ou do chão): volta na hora.
                if (IsOutsideRoom(pos)) { scratch.Add(p); continue; }
                if (pos.y > config.respawnBelowY) continue;
                fallTimers.TryGetValue(p, out float t);
                t += dt;
                fallTimers[p] = t;
                if (t > config.respawnDelay) scratch.Add(p);
            }
            foreach (var p in scratch)
            {
                fallTimers.Remove(p);
                Recover(p);
            }
        }

        /// <summary>Peça caída: volta para a silhueta livre dela (bancada/painel) ou para cima da caixa de peças.</summary>
        void Recover(W22Part p)
        {
            foreach (var t in orgTargets)
                if (t.partId == p.partId && t.occupant == null && CurrentPhase != Phase.Organization)
                {
                    p.AttachTo(t, 0f);
                    p.SetState(W22PartState.None);
                    ui.Toast($"{NameOf(p.partId)} caiu e voltou para a bancada.", 2f);
                    return;
                }
            if (crateArea == null) return;
            var c = crateArea.transform.TransformPoint(crateArea.center);
            var size = Vector3.Scale(crateArea.size, crateArea.transform.lossyScale);
            var pos = c + new Vector3(UnityEngine.Random.Range(-0.3f, 0.3f) * size.x, size.y * 0.5f + 0.15f, UnityEngine.Random.Range(-0.3f, 0.3f) * size.z);
            p.PlaceAt(pos, Quaternion.Euler(0, UnityEngine.Random.Range(0f, 360f), 0));
            ui.Toast($"{(PartNames.ContainsKey(p.partId) ? NameOf(p.partId) : "Peça")} caiu e voltou para a caixa.", 2f);
        }

        // ================================================================ feedback (seção 6: som e vibração)
        void Feedback(W22PartState s, IXRSelectInteractor interactor)
        {
            var input = interactor as XRBaseInputInteractor;
            switch (s)
            {
                case W22PartState.Correct:
                    Play(okClip);
                    if (input != null) input.SendHapticImpulse(0.3f, 0.08f);
                    break;
                case W22PartState.WrongOrder:
                    Play(errClip);
                    if (input != null) input.SendHapticImpulse(0.5f, 0.18f);
                    break;
                case W22PartState.WrongPlace:
                    Play(errClip);
                    if (input != null) input.SendHapticImpulse(0.9f, 0.3f);
                    break;
            }
        }

        void BuildAudio()
        {
            audioSource = gameObject.AddComponent<AudioSource>();
            audioSource.playOnAwake = false;
            audioSource.spatialBlend = 0f;
            audioSource.volume = 0.6f;
            okClip = Tone("ok", new[] { 880f, 1320f }, 0.09f);
            errClip = Tone("erro", new[] { 220f, 180f }, 0.14f);
            stepClip = Tone("etapa", new[] { 660f, 880f, 1100f }, 0.11f);
        }

        void Play(AudioClip c)
        {
            if (audioSource != null && c != null) audioSource.PlayOneShot(c);
        }

        static AudioClip Tone(string name, float[] freqs, float noteLen)
        {
            int rate = 44100, perNote = Mathf.RoundToInt(rate * noteLen);
            var data = new float[perNote * freqs.Length];
            for (int n = 0; n < freqs.Length; n++)
                for (int i = 0; i < perNote; i++)
                {
                    float env = Mathf.Min(1f, i / (rate * 0.005f)) * (1f - (float)i / perNote);
                    data[n * perNote + i] = Mathf.Sin(2f * Mathf.PI * freqs[n] * i / rate) * env * 0.5f;
                }
            var clip = AudioClip.Create(name, data.Length, 1, rate, false);
            clip.SetData(data, 0);
            return clip;
        }

        // ================================================================ utilidades
        static Transform FindDeep(Transform root, string name)
        {
            if (root.name == name) return root;
            foreach (Transform c in root)
            {
                var r = FindDeep(c, name);
                if (r != null) return r;
            }
            return null;
        }

        /// <summary>
        /// Sem andar pelo analógico, a parafusadeira (no armário à esquerda) e o lugar dela (no painel, atrás da
        /// bancada) ficavam fora de alcance. Os dois vão para o centro da bancada, deitados: o lugar atrás, a
        /// ferramenta na frente.
        /// </summary>
        void BringToolsWithinReach()
        {
            foreach (var tool in W22Part.All)
            {
                if (!tool.IsTool) continue;
                W22SnapTarget home = null;
                foreach (var t in W22SnapTarget.All)
                    if (!t.assembly && t.partId == tool.partId) { home = t; break; }
                if (home == null) continue;
                var bench = GameObject.Find("Bancada");
                if (bench == null) continue;
                float top = BenchTop(new Vector3(0f, 2f, 0.8f));
                if (float.IsNaN(top)) continue;

                // Lugar: deitado (a face que olhava para a pessoa no painel passa a olhar para cima).
                var holder = home.transform.parent != null ? home.transform.parent : home.transform;
                var lay = Quaternion.FromToRotation(Vector3.back, Vector3.up);
                holder.rotation = lay * holder.rotation;
                holder.position += new Vector3(0f, 0f, 1.0f) - home.transform.position;
                // Apoia a ferramenta (na pose de encaixe) no tampo.
                tool.transform.SetPositionAndRotation(home.transform.position, home.transform.rotation);
                float lift = top + 0.004f - LowestPoint(tool);
                holder.position += new Vector3(0f, lift, 0f);

                // Ferramenta: na frente do lugar, mesma pose.
                var rot = home.transform.rotation;
                tool.transform.SetPositionAndRotation(home.transform.position + new Vector3(0f, 0f, -0.36f), rot);
                tool.PlaceAt(tool.transform.position, rot);
            }
        }

        static float BenchTop(Vector3 from)
        {
            foreach (var h in Physics.RaycastAll(from, Vector3.down, 3f, ~0, QueryTriggerInteraction.Ignore))
                if (h.collider.GetComponentInParent<W22Part>() == null && h.point.y > 0.5f) return h.point.y;
            return float.NaN;
        }

        static float LowestPoint(W22Part p)
        {
            float y = float.MaxValue;
            foreach (var r in p.GetComponentsInChildren<Renderer>())
                if (r.enabled) y = Mathf.Min(y, r.bounds.min.y);
            return y == float.MaxValue ? p.transform.position.y : y;
        }

        /// <summary>
        /// RF01: a cada partida as peças caem na caixa em ordem e rotação aleatórias e se acomodam
        /// pela física (enquanto o aluno lê as instruções), formando uma pilha natural.
        /// </summary>
        void DropIntoCrate()
        {
            var crate = new List<W22Part>();
            foreach (var p in W22Part.All) if (p.partId != "P12" && p.transform.parent != null && p.transform.parent.name == "Pecas") crate.Add(p);
            if (crateArea == null || crate.Count == 0) return;
            PackInto(crate, crateArea);
        }
    }
}
