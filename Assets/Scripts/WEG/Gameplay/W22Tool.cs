using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Interactables;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

namespace WEG.W22
{
    /// <summary>
    /// Parafusadeira na mão: com o bit encostado num parafuso, o grupo de parafusos daquela peça é apertado.
    /// Fácil/médio: basta encostar. Difícil: segurar o botão lateral (grip, que é o "ativar" do XRI).
    /// </summary>
    [RequireComponent(typeof(W22Part))]
    public class W22Tool : MonoBehaviour
    {
        public bool canTighten;
        public Transform tip;
        [Tooltip("Distância máxima (m) entre a ponta da ferramenta e a cabeça do parafuso.")]
        public float reach = 0.06f;
        [Tooltip("Direção do bit no espaço da ferramenta.")]
        public Vector3 bitAxis = Vector3.up;
        [Tooltip("Ângulo máximo (graus) entre o bit e o eixo do parafuso.")]
        public float alignTolerance = 35f;
        [Tooltip("Parte que gira com o gatilho (mandril).")]
        public Transform spinner;
        public float spinSpeed = 1440f;

        XRGrabInteractable grab;
        W22GameManager manager;
        bool active;
        [System.NonSerialized] public bool warned;

        public Vector3 TipWorld => tip != null ? tip.position : transform.position;
        /// <summary>Base do bit (mandril): a distância ao parafuso é medida ao longo de todo o bit.</summary>
        public Vector3 BitBase => spinner != null ? spinner.position : TipWorld;
        [System.NonSerialized] public bool tightening;
        public Vector3 BitDirection => transform.TransformDirection(bitAxis).normalized;
        public bool IsActive => active;

        public XRBaseInputInteractor Holder =>
            grab != null && grab.isSelected ? grab.firstInteractorSelecting as XRBaseInputInteractor : null;

        void Awake() => grab = GetComponent<XRGrabInteractable>();

        void OnEnable()
        {
            if (grab == null) return;
            grab.activated.AddListener(OnActivated);
            grab.deactivated.AddListener(OnDeactivated);
            grab.selectExited.AddListener(OnReleased);
        }

        void OnDisable()
        {
            if (grab == null) return;
            grab.activated.RemoveListener(OnActivated);
            grab.deactivated.RemoveListener(OnDeactivated);
            grab.selectExited.RemoveListener(OnReleased);
        }

        public void Bind(W22GameManager m) => manager = m;

        void OnActivated(ActivateEventArgs args) { active = true; warned = false; }
        void OnDeactivated(DeactivateEventArgs args) { active = false; }
        void OnReleased(SelectExitEventArgs args) { active = false; }

        /// <summary>O bit está alinhado com o parafuso, entrando pela cabeça (screwUp aponta para fora da peça).</summary>
        public bool AlignedWith(Vector3 screwUp) => Vector3.Angle(BitDirection, -screwUp) <= alignTolerance;

        void Update()
        {
            tightening = false;
            // Fácil/médio: basta encostar o bit no parafuso. Difícil: segurar o botão lateral (grip).
            bool on = active || W22Assist.AutoDrill;
            if (on && manager != null && grab.isSelected) manager.TickTool(this, Time.deltaTime);
            if (spinner != null && (tightening || active)) spinner.Rotate(Vector3.up, spinSpeed * (tightening ? 1f : 0.5f) * Time.deltaTime, Space.Self);
        }
    }
}
