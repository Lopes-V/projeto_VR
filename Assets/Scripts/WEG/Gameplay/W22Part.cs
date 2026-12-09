using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

namespace WEG.W22
{
    /// <summary>Peça que o usuário pega, solta e encaixa (RF02, RF04).</summary>
    [RequireComponent(typeof(Rigidbody))]
    public class W22Part : MonoBehaviour
    {
        public string partId;
        public bool isDistractor;

        [System.NonSerialized] public W22SnapTarget current;
        [System.NonSerialized] public W22PartState state;
        [System.NonSerialized] public bool shipped;      // saiu na esteira com o motor (não volta mais)

        [Header("Parafuso")]
        [Tooltip("Quanto o parafuso fica para fora (m) antes de apertar.")]
        public float looseOffset = 0.012f;
        [Tooltip("Voltas visuais até apertar.")]
        public float turns = 3f;
        [System.NonSerialized] public bool tight;
        [System.NonSerialized] public float tightenProgress;

        public Rigidbody Body { get; private set; }
        public XRGrabInteractable Grab { get; private set; }
        public W22Outline Outline { get; private set; }
        public bool IsTool { get; private set; }
        public bool IsHeld => Grab != null && Grab.isSelected;
        public Vector3 LocalCenter { get; private set; }
        public Vector3 WorldCenter => transform.TransformPoint(LocalCenter);
        /// <summary>Colisores da própria peça (sem os de peças presas a ela, como rolamentos no rotor).</summary>
        public Collider[] Colliders { get; private set; }

        // Registro das peças ativas (o kit de cada pedido é criado em tempo de execução).
        static readonly List<W22Part> all = new List<W22Part>();
        public static IReadOnlyList<W22Part> All => all;

        W22GameManager manager;
        Coroutine snapAnim;

        // Caixa local da peça (união dos colisores dela), para medir chão, teto e estruturas sem esperar a física.
        Bounds localBounds;
        bool hasLocalBounds;
        bool clamping;
        static readonly Collider[] overlapBuffer = new Collider[32];
        const float PushSkin = 0.002f; // folga (m) deixada ao empurrar a peça para fora de uma estrutura

        void Awake()
        {
            Body = GetComponent<Rigidbody>();
            Grab = GetComponent<XRGrabInteractable>();
            Outline = GetComponent<W22Outline>();
            IsTool = GetComponent<W22Tool>() != null;
            Colliders = GetComponents<Collider>();
            var mc = GetComponent<MeshCollider>();
            var box = GetComponent<BoxCollider>();
            if (mc != null && mc.sharedMesh != null) LocalCenter = mc.sharedMesh.bounds.center;
            else if (box != null) LocalCenter = box.center;
            else LocalCenter = Vector3.zero;

            foreach (var c in Colliders)
            {
                Bounds b;
                if (c is MeshCollider m && m.sharedMesh != null) b = m.sharedMesh.bounds;
                else if (c is BoxCollider bc) b = new Bounds(bc.center, bc.size);
                else continue;
                if (!hasLocalBounds) { localBounds = b; hasLocalBounds = true; }
                else localBounds.Encapsulate(b);
            }
        }

        void OnEnable()
        {
            if (!all.Contains(this)) all.Add(this);
            if (Grab == null) return;
            Grab.selectEntered.AddListener(OnGrabbed);
            Grab.selectExited.AddListener(OnReleased);
        }

        void OnDisable()
        {
            StopHeldClamp();
            all.Remove(this);
            if (Grab == null) return;
            Grab.selectEntered.RemoveListener(OnGrabbed);
            Grab.selectExited.RemoveListener(OnReleased);
        }

        void LateUpdate()
        {
            if (clamping) ClampHeld();
        }

        // ---------------------------------------------------------------- chão e teto (peça na mão)
        void StartHeldClamp()
        {
            if (clamping) return;
            clamping = true;
            // O XRI posiciona a peça em Update e de novo em onBeforeRender. Inscrever aqui, depois dele (que se inscreveu ao abrir
            // a cena), faz o limite valer na pose que vai para a tela, sem tremer.
            Application.onBeforeRender += ClampHeld;
        }

        void StopHeldClamp()
        {
            if (!clamping) return;
            clamping = false;
            Application.onBeforeRender -= ClampHeld;
        }

        /// <summary>Na mão a peça atravessa paredes e móveis, mas não o chão nem o teto (limites em W22GameConfig).</summary>
        void ClampHeld()
        {
            if (!clamping) return;
            if (!IsHeld) { StopHeldClamp(); return; } // soltou por cancelamento: para de vigiar
            var cfg = manager != null ? manager.config : null;
            float floorY = cfg != null ? cfg.heldFloorY : 0f;
            float ceilingY = cfg != null ? cfg.heldCeilingY : 3.6f;
            float lo, hi;
            if (TryWorldBounds(out var mn, out var mx)) { lo = mn.y; hi = mx.y; }
            else lo = hi = transform.position.y;
            float dy = 0f;
            if (lo < floorY) dy = floorY - lo;
            else if (hi > ceilingY) dy = ceilingY - hi;
            if (dy != 0f) transform.position += new Vector3(0f, dy, 0f);
        }

        /// <summary>Caixa da peça no mundo (8 cantos da caixa local). Vale já no quadro em que o Transform mudou.</summary>
        bool TryWorldBounds(out Vector3 min, out Vector3 max)
        {
            min = max = transform.position;
            if (!hasLocalBounds) return false;
            var c = localBounds.center;
            var e = localBounds.extents;
            for (int i = 0; i < 8; i++)
            {
                var w = transform.TransformPoint(c + new Vector3((i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z));
                if (i == 0) min = max = w;
                else { min = Vector3.Min(min, w); max = Vector3.Max(max, w); }
            }
            return true;
        }

        // ---------------------------------------------------------------- soltar dentro de estruturas
        /// <summary>
        /// Estrutura = colisor fixo ou de cenário (parede, bancada, estante, esteira, caixa...). Não contam: gatilhos, outras peças,
        /// o corpo e as mãos do jogador e malhas côncavas (a física do Unity não calcula saída para elas).
        /// </summary>
        static bool IsStructure(Collider o)
        {
            if (o == null || o.isTrigger || o is CharacterController) return false;
            if (o is MeshCollider m && !m.convex) return false;
            if (o.GetComponentInParent<W22Part>() != null) return false;
            if (o.GetComponentInParent<Unity.XR.CoreUtils.XROrigin>() != null) return false;
            return true;
        }

        /// <summary>
        /// Tira a peça de dentro de qualquer estrutura em que ela esteja, pela menor saída. Chamar logo depois de soltar, com os
        /// colisores da peça já sólidos. Retorna true se a peça mudou de lugar.
        /// </summary>
        public bool PushOutOfStructures()
        {
            if (!hasLocalBounds) return false;
            bool movedAny = false;
            for (int iter = 0; iter < 6; iter++)
            {
                Physics.SyncTransforms();
                if (!TryWorldBounds(out var mn, out var mx)) break;
                var half = (mx - mn) * 0.5f + Vector3.one * 0.01f;
                int n = Physics.OverlapBoxNonAlloc((mn + mx) * 0.5f, half, overlapBuffer, Quaternion.identity, ~0, QueryTriggerInteraction.Ignore);
                bool moved = false;
                for (int i = 0; i < n; i++)
                {
                    var other = overlapBuffer[i];
                    if (!IsStructure(other)) continue;
                    foreach (var c in Colliders)
                    {
                        if (c == null || !c.enabled || c.isTrigger) continue;
                        if (c is MeshCollider cm && !cm.convex) continue;
                        if (Physics.ComputePenetration(c, c.transform.position, c.transform.rotation,
                                other, other.transform.position, other.transform.rotation, out var dir, out var dist) && dist > 0f)
                        {
                            transform.position += dir * (dist + PushSkin);
                            moved = true;
                        }
                    }
                }
                if (!moved) break;
                movedAny = true;
            }
            if (movedAny) { Physics.SyncTransforms(); SyncBody(); }
            return movedAny;
        }

        public void Bind(W22GameManager m) => manager = m;

        /// <summary>Na mão a peça não colide com nada (não trava, não treme, não empurra); solta, volta a colidir.</summary>
        public void SetHeldPhysics(bool held)
        {
            foreach (var c in Colliders) if (c != null) c.isTrigger = held;
        }

        void OnGrabbed(SelectEnterEventArgs args)
        {
            StopSnap();
            SetHeldPhysics(true);
            StartHeldClamp();
            // Segunda mão no rotor: não é um novo "pegar".
            if (Grab != null && Grab.interactorsSelecting.Count > 1) return;
            if (Grab != null) Grab.throwOnDetach = true; // solta com a velocidade da mão
            if (manager != null) manager.OnPartGrabbed(this);
        }

        void OnReleased(SelectExitEventArgs args)
        {
            if (args.isCanceled) return;
            // Ainda segura pela outra mão: só soltou uma delas.
            if (Grab != null && Grab.isSelected) return;
            StopHeldClamp();
            SetHeldPhysics(false);
            if (manager != null) manager.OnPartReleased(this, args.interactorObject);
        }

        public void SetState(W22PartState s)
        {
            state = s;
            if (Outline != null) Outline.Show(s);
        }

        /// <summary>Prende a peça no ponto de encaixe, deslizando suavemente até a posição.</summary>
        public void AttachTo(W22SnapTarget t, float animTime = 0f)
        {
            StopSnap();
            current = t;
            t.occupant = this;
            // Encaixada: sem arremesso (o XRI tentaria lançar um corpo cinemático).
            if (Grab != null) Grab.throwOnDetach = false;
            if (!Body.isKinematic)
            {
                Body.linearVelocity = Vector3.zero;
                Body.angularVelocity = Vector3.zero;
            }
            Body.isKinematic = true;
            // Encaixada (e possivelmente filha de outra peça): sem interpolação para não atrasar nem "voltar".
            Body.interpolation = RigidbodyInterpolation.None;
            transform.SetParent(t.transform, true);
            tight = false;
            tightenProgress = 0f;
            Vector3 endPos = t.requiresTightening ? Vector3.up * looseOffset : Vector3.zero;
            Quaternion endRot = Quaternion.identity;
            if (animTime > 0f && isActiveAndEnabled)
                snapAnim = StartCoroutine(SnapRoutine(transform.localPosition, transform.localRotation, endPos, endRot, animTime));
            else
            {
                transform.localPosition = endPos;
                transform.localRotation = endRot;
                SyncBody();
            }
        }

        IEnumerator SnapRoutine(Vector3 p0, Quaternion r0, Vector3 p1, Quaternion r1, float time)
        {
            for (float t = 0f; t < 1f; t += Time.deltaTime / time)
            {
                float k = 1f - (1f - t) * (1f - t); // desacelera no fim
                transform.localPosition = Vector3.LerpUnclamped(p0, p1, k);
                transform.localRotation = Quaternion.SlerpUnclamped(r0, r1, k);
                SyncBody();
                yield return null;
            }
            transform.localPosition = p1;
            transform.localRotation = r1;
            SyncBody();
            snapAnim = null;
        }

        void StopSnap()
        {
            if (snapAnim == null) return;
            StopCoroutine(snapAnim);
            snapAnim = null;
        }

        /// <summary>Copia a pose do Transform para o Rigidbody (evita a peça "voltar" para a pose antiga).</summary>
        public void SyncBody()
        {
            Body.position = transform.position;
            Body.rotation = transform.rotation;
        }

        /// <summary>Parafuso: sobe/desce ao longo do próprio eixo (Y do encaixe) e gira conforme o aperto.</summary>
        public void ApplyScrewPose()
        {
            StopSnap();
            float k = Mathf.Clamp01(tightenProgress);
            transform.localPosition = Vector3.up * looseOffset * (1f - k);
            transform.localRotation = Quaternion.Euler(0f, -k * turns * 360f, 0f);
            if (Body != null) SyncBody();
        }

        /// <summary>Solta a peça no mundo, com gravidade.</summary>
        public void Detach(bool physics)
        {
            StopSnap();
            if (current != null && current.occupant == this) current.occupant = null;
            current = null;
            tight = false;
            tightenProgress = 0f;
            transform.SetParent(null, true);
            SyncBody();
            Body.isKinematic = !physics;
            Body.interpolation = physics ? RigidbodyInterpolation.Interpolate : RigidbodyInterpolation.None;
            if (physics) Body.WakeUp();
        }

        /// <summary>Coloca a peça solta numa pose, parada (usado para devolver peças caídas e montar kits).</summary>
        public void PlaceAt(Vector3 pos, Quaternion rot)
        {
            StopSnap();
            transform.SetParent(null, true);
            transform.SetPositionAndRotation(pos, rot);
            Body.isKinematic = false;
            SyncBody();
            Body.linearVelocity = Vector3.zero;
            Body.angularVelocity = Vector3.zero;
            Body.interpolation = RigidbodyInterpolation.Interpolate;
            Body.WakeUp();
        }
    }
}
