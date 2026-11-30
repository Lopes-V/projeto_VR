using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

namespace WEG.W22
{
    /// <summary>
    /// Botão "ENVIAR MOTOR" do console da estação: apertar (dedo/controle, grip ou raio) manda o motor
    /// para a inspeção. Pisca em verde quando o motor está pronto.
    /// </summary>
    [RequireComponent(typeof(XRSimpleInteractable))]
    public class W22DispatchButton : MonoBehaviour
    {
        public W22GameManager manager;
        public Renderer capRenderer;
        [Tooltip("Curso do botão ao ser apertado (m).")]
        public float pressDepth = 0.01f;

        static readonly int EmissionId = Shader.PropertyToID("_EmissionColor");
        static readonly Color Green = new Color(0.15f, 0.95f, 0.3f);

        XRSimpleInteractable interactable;
        Material capMat;
        Vector3 rest;
        float pressTimer, cooldown;
        bool ready;

        void Awake()
        {
            interactable = GetComponent<XRSimpleInteractable>();
            rest = transform.localPosition;
            if (capRenderer != null)
            {
                capMat = capRenderer.material;
                capMat.EnableKeyword("_EMISSION");
            }
        }

        void OnEnable() => interactable.selectEntered.AddListener(OnPressed);
        void OnDisable() => interactable.selectEntered.RemoveListener(OnPressed);

        public void SetReady(bool value) => ready = value;

        void OnPressed(SelectEnterEventArgs args)
        {
            pressTimer = 0.25f;
            if (cooldown > 0f) return;
            cooldown = 0.6f;
            if (manager != null) manager.RequestDispatch();
        }

        void Update()
        {
            pressTimer -= Time.deltaTime;
            cooldown -= Time.deltaTime;
            transform.localPosition = rest - transform.localRotation * Vector3.up * (pressTimer > 0f ? pressDepth : 0f);
            if (capMat != null)
            {
                float k = ready ? 1.2f + Mathf.Sin(Time.time * 6f) * 0.8f : 0.25f;
                capMat.SetColor(EmissionId, Green * k);
            }
        }
    }
}
