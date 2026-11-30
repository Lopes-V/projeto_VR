using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Interactables;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

namespace WEG.W22
{
    /// <summary>
    /// Mesa giratória da estação: o usuário segura uma das manoplas (grip) e arrasta a mão em volta
    /// para girar o motor e alcançar o lado traseiro sem andar. Ao soltar perto de 0/90/180/270°, assenta no batente.
    /// </summary>
    [RequireComponent(typeof(XRSimpleInteractable))]
    public class W22Turntable : MonoBehaviour
    {
        [Tooltip("Passo dos batentes (graus).")]
        public float detentStep = 90f;
        [Tooltip("Distância (graus) em que a mesa é puxada para o batente ao soltar.")]
        public float detentCapture = 12f;
        [Tooltip("Velocidade (graus/s) ao assentar no batente.")]
        public float settleSpeed = 160f;

        XRSimpleInteractable interactable;
        IXRSelectInteractor holder;
        Quaternion baseRotation;
        float yaw, lastHandAngle;

        public float Yaw => yaw;

        void Awake()
        {
            interactable = GetComponent<XRSimpleInteractable>();
            baseRotation = transform.localRotation;
        }

        void OnEnable()
        {
            interactable.selectEntered.AddListener(OnSelectEntered);
            interactable.selectExited.AddListener(OnSelectExited);
        }

        void OnDisable()
        {
            interactable.selectEntered.RemoveListener(OnSelectEntered);
            interactable.selectExited.RemoveListener(OnSelectExited);
            holder = null;
        }

        /// <summary>Liga/desliga as manoplas (a mesa não gira com o palete andando na esteira).</summary>
        public void SetInteractable(bool on)
        {
            interactable.enabled = on;
            if (!on) holder = null;
        }

        void OnSelectEntered(SelectEnterEventArgs args)
        {
            holder = args.interactorObject;
            lastHandAngle = HandAngle();
        }

        void OnSelectExited(SelectExitEventArgs args)
        {
            if (args.interactorObject == holder) holder = null;
        }

        float HandAngle()
        {
            var p = holder.GetAttachTransform(interactable).position;
            var local = transform.parent != null ? transform.parent.InverseTransformPoint(p) : p;
            local -= transform.localPosition;
            return Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
        }

        void Update()
        {
            if (holder != null)
            {
                float a = HandAngle();
                yaw += Mathf.DeltaAngle(lastHandAngle, a);
                lastHandAngle = a;
            }
            else
            {
                float target = Mathf.Round(yaw / detentStep) * detentStep;
                if (Mathf.Abs(Mathf.DeltaAngle(yaw, target)) < detentCapture)
                    yaw = Mathf.MoveTowardsAngle(yaw, target, settleSpeed * Time.deltaTime);
            }
            yaw = Mathf.Repeat(yaw + 180f, 360f) - 180f;
            transform.localRotation = Quaternion.Euler(0f, yaw, 0f) * baseRotation;
        }
    }
}
