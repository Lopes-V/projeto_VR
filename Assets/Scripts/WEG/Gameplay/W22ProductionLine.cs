using System.Collections;
using TMPro;
using UnityEngine;

namespace WEG.W22
{
    /// <summary>
    /// Esteira da linha: leva os paletes da entrada à estação de montagem, da estação à inspeção
    /// de qualidade e da inspeção à expedição. A lona da esteira anda junto com o palete.
    /// </summary>
    public class W22ProductionLine : MonoBehaviour
    {
        [Header("Pontos da linha (centro do palete)")]
        public Transform entrancePoint;
        public Transform stationPoint;
        public Transform inspectionPoint;
        public Transform exitPoint;

        [Header("Esteira")]
        public Renderer[] belts;
        [Tooltip("Comprimento (m) de uma repetição da textura da lona.")]
        public float beltTextureMeters = 0.5f;
        public float speed = 0.7f;
        public float acceleration = 0.8f;

        [Header("Inspeção de qualidade")]
        public TextMeshPro screen;
        public Transform scanBar;
        public float scanHalfTravel = 0.5f;
        public Renderer statusLamp;

        static readonly int EmissionId = Shader.PropertyToID("_EmissionColor");
        public static readonly Color Neutral = new Color(0.55f, 0.75f, 0.95f);
        public static readonly Color Approved = new Color(0.2f, 0.95f, 0.35f);
        public static readonly Color Rejected = new Color(0.95f, 0.2f, 0.15f);

        Material[] beltMats;
        Material lampMat;
        float beltOffset, beltSpeed;
        int moving;

        void Awake()
        {
            beltMats = new Material[belts != null ? belts.Length : 0];
            for (int i = 0; i < beltMats.Length; i++) beltMats[i] = belts[i] != null ? belts[i].material : null;
            if (statusLamp != null)
            {
                lampMat = statusLamp.material;
                lampMat.EnableKeyword("_EMISSION");
            }
            if (scanBar != null) scanBar.gameObject.SetActive(false);
            SetScreen("LINHA W22\n<size=60%>aguardando motor</size>", Neutral);
        }

        void Update()
        {
            if (moving <= 0) return;
            beltOffset -= beltSpeed * Time.deltaTime / Mathf.Max(0.05f, beltTextureMeters);
            foreach (var m in beltMats) if (m != null) m.mainTextureOffset = new Vector2(beltOffset, 0f);
        }

        /// <summary>Leva o palete até o ponto, acelerando e freando suavemente.</summary>
        public IEnumerator MoveTo(Transform pallet, Vector3 target)
        {
            moving++;
            float v = 0f;
            try
            {
                while (pallet != null)
                {
                    var d = target - pallet.position;
                    float dist = d.magnitude;
                    if (dist < 0.002f) break;
                    float vStop = Mathf.Sqrt(2f * acceleration * dist);
                    v = Mathf.Min(v + acceleration * Time.deltaTime, speed, vStop + 0.02f);
                    beltSpeed = v;
                    pallet.position += d / dist * Mathf.Min(v * Time.deltaTime, dist);
                    yield return null;
                }
                if (pallet != null) pallet.position = target;
            }
            finally { moving--; }
        }

        /// <summary>Animação da barra de leitura passando sobre o motor.</summary>
        public IEnumerator Scan(float seconds)
        {
            SetScreen("INSPECIONANDO...", Neutral);
            if (scanBar == null) { yield return new WaitForSeconds(seconds); yield break; }
            var rest = scanBar.localPosition;
            scanBar.gameObject.SetActive(true);
            for (float t = 0f; t < seconds; t += Time.deltaTime)
            {
                float x = Mathf.Sin(t / seconds * Mathf.PI * 4f) * scanHalfTravel;
                scanBar.localPosition = rest + new Vector3(x, 0f, 0f);
                yield return null;
            }
            scanBar.localPosition = rest;
            scanBar.gameObject.SetActive(false);
        }

        public void SetScreen(string text, Color color)
        {
            if (screen != null)
            {
                screen.text = text;
                screen.color = color;
            }
            if (lampMat != null) lampMat.SetColor(EmissionId, color * 2f);
        }
    }
}
