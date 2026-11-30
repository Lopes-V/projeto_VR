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
            all.Remove(this);
            if (Grab == null) return;
            Grab.selectEntered.RemoveListener(OnGrabbed);
            Grab.selectExited.RemoveListener(OnReleased);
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
