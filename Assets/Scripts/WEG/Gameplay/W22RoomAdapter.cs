using System.Collections;
using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;
#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine.Android;
#endif

namespace WEG.W22
{
    /// <summary>
    /// Ajusta a oficina à sala real: lê o mapa do Quest (Space Setup: piso, paredes, móveis) e gira/move
    /// o jogador para que bancada, estação e o espaço de andar caiam em área livre.
    /// A oficina fica parada; o XR Origin é que se move. Só no headset (no Editor não faz nada).
    /// </summary>
    public class W22RoomAdapter : MonoBehaviour
    {
        const string ScenePermission = "com.oculus.permission.USE_SCENE";

        [Tooltip("Até que distância (m) de onde a pessoa está a oficina pode ser posicionada.")]
        public float searchRadius = 1.5f;
        [Tooltip("Tempo máximo (s) esperando o mapa da sala.")]
        public float waitForRoom = 6f;
        [Tooltip("Móvel com o topo acima desta altura (m) atrapalha as mãos sobre a bancada.")]
        public float tallHeight = 0.6f;

        public bool HasRoom { get; private set; }
        public string LastReport { get; private set; } = "";

        XROrigin origin;
        ARPlaneManager planes;
        ARBoundingBoxManager boxes;
        W22UI ui;
        Vector3 spawnPos;
        float spawnYaw;
        bool busy;

        readonly List<W22RoomSolver.Obstacle> obstacles = new List<W22RoomSolver.Obstacle>();
        readonly List<Vector2> floor = new List<Vector2>();

        public void Init(XROrigin o, Vector3 pos, float yaw, W22UI hud)
        {
            origin = o;
            spawnPos = pos;
            spawnYaw = yaw;
            ui = hud;
        }

        IEnumerator Start()
        {
            if (Application.isEditor || origin == null) yield break;
            busy = true;
#if UNITY_ANDROID && !UNITY_EDITOR
            if (!Permission.HasUserAuthorizedPermission(ScenePermission))
            {
                Permission.RequestUserPermission(ScenePermission);
                float t = 0f;
                while (!Permission.HasUserAuthorizedPermission(ScenePermission) && t < 20f) { t += Time.unscaledDeltaTime; yield return null; }
                if (!Permission.HasUserAuthorizedPermission(ScenePermission))
                {
                    busy = false;
                    Report("Sem permissão para ler a sala: a oficina fica na posição padrão.");
                    StandardPosition();
                    yield break;
                }
            }
#endif
            if (FindAnyObjectByType<ARSession>() == null) new GameObject("AR Session").AddComponent<ARSession>();
            planes = origin.GetComponent<ARPlaneManager>();
            if (planes == null) planes = origin.gameObject.AddComponent<ARPlaneManager>();
            planes.requestedDetectionMode = PlaneDetectionMode.Horizontal | PlaneDetectionMode.Vertical;
            boxes = origin.GetComponent<ARBoundingBoxManager>();
            if (boxes == null) boxes = origin.gameObject.AddComponent<ARBoundingBoxManager>();

            // Espera o mapa chegar (piso + algo mais); o Quest entrega tudo de uma vez logo após iniciar.
            float waited = 0f;
            while (waited < waitForRoom && !HasFloor()) { waited += Time.unscaledDeltaTime; yield return null; }
            yield return new WaitForSecondsRealtime(0.5f); // móveis costumam chegar logo depois do piso
            busy = false;
            if (!Adapt()) StandardPosition();
        }

        /// <summary>Sem mapa da sala: a pessoa começa no ponto em pé da oficina, olhando para a bancada.</summary>
        void StandardPosition()
        {
            var loco = GetComponent<W22Locomotion>();
            if (loco != null) loco.Recenter();
            if (ui != null) ui.Reposition();
        }

        bool HasFloor()
        {
            if (planes == null) return false;
            foreach (var p in planes.trackables)
                if ((p.classifications & PlaneClassifications.Floor) != 0) return true;
            return false;
        }

        /// <summary>Refaz o ajuste com a posição atual da pessoa. Retorna false se não há mapa da sala.</summary>
        public bool Adapt()
        {
            if (busy || origin == null || planes == null) return false;
            Collect();
            if (floor.Count < 3 && obstacles.Count == 0)
            {
                HasRoom = false;
                Report("Sala não mapeada: faça o Space Setup no Quest (Configurações > Espaço físico) para a oficina se ajustar ao seu espaço.");
                return false;
            }
            HasRoom = true;

            var cam = origin.Camera.transform;
            var camLocal = origin.transform.InverseTransformPoint(cam.position);
            var fwdLocal = origin.transform.InverseTransformDirection(cam.forward);
            float userYaw = Mathf.Atan2(fwdLocal.x, fwdLocal.z) * Mathf.Rad2Deg;
            var t0 = Time.realtimeSinceStartup;
            var r = W22RoomSolver.Solve(new Vector2(camLocal.x, camLocal.z), userYaw, obstacles, floor.Count >= 3 ? floor : null, searchRadius);
            float ms = (Time.realtimeSinceStartup - t0) * 1000f;
            if (!r.found) { Report("Não achei espaço livre perto de você."); return true; }

            Place(r.position, r.yaw);
            int pct = Mathf.RoundToInt(100f * r.score / Mathf.Max(1f, r.maxScore));
            Debug.Log($"[W22Room] piso={floor.Count} pts, obstáculos={obstacles.Count}, pos={r.position}, giro={r.yaw:0}°, livre={pct}% ({r.blocked}), {ms:0} ms");
            Report(pct >= 95 ? "Oficina ajustada ao seu espaço livre." :
                $"Oficina ajustada ao seu espaço ({pct}% da área livre). Cuidado ao andar: {Friendly(r.blocked)}.");
            return true;
        }

        void Collect()
        {
            obstacles.Clear();
            floor.Clear();
            float bestFloorArea = 0f;
            foreach (var p in planes.trackables)
            {
                if (p.trackingState == TrackingState.None) continue;
                var c = p.classifications;
                if ((c & PlaneClassifications.Floor) != 0)
                {
                    float area = p.size.x * p.size.y;
                    if (area <= bestFloorArea) continue;
                    bestFloorArea = area;
                    floor.Clear();
                    var b = p.boundary;
                    for (int i = 0; i < b.Length; i++)
                    {
                        var w = p.transform.TransformPoint(new Vector3(b[i].x, 0f, b[i].y));
                        var l = origin.transform.InverseTransformPoint(w);
                        floor.Add(new Vector2(l.x, l.z));
                    }
                    continue;
                }
                if ((c & PlaneClassifications.Ceiling) != 0) continue;

                var center = origin.transform.InverseTransformPoint(p.transform.TransformPoint(new Vector3(p.centerInPlaneSpace.x, 0f, p.centerInPlaneSpace.y)));
                var right = origin.transform.InverseTransformDirection(p.transform.right);
                if (p.alignment == PlaneAlignment.Vertical)
                {
                    // Parede, porta, janela: faixa fina no chão.
                    obstacles.Add(new W22RoomSolver.Obstacle(
                        W22RoomSolver.Box(new Vector2(center.x, center.z), new Vector2(right.x, right.z), p.size.x * 0.5f, 0.08f), true));
                }
                else
                {
                    // Mesa, sofá, assento: tampo horizontal.
                    obstacles.Add(new W22RoomSolver.Obstacle(
                        W22RoomSolver.Box(new Vector2(center.x, center.z), new Vector2(right.x, right.z), p.size.x * 0.5f, p.size.y * 0.5f),
                        center.y > tallHeight));
                }
            }
            if (boxes != null)
                foreach (var bb in boxes.trackables)
                {
                    if (bb.trackingState == TrackingState.None) continue;
                    var center = origin.transform.InverseTransformPoint(bb.transform.position);
                    var right = origin.transform.InverseTransformDirection(bb.transform.right);
                    var size = bb.size;
                    bool tall = center.y + size.y * 0.5f > tallHeight || size.y > tallHeight;
                    obstacles.Add(new W22RoomSolver.Obstacle(
                        W22RoomSolver.Box(new Vector2(center.x, center.z), new Vector2(right.x, right.z), size.x * 0.5f + 0.05f, size.z * 0.5f + 0.05f), tall));
                }
        }

        /// <summary>Move o XR Origin para que o ponto (pos, yaw) da sala real coincida com o ponto em pé da oficina.</summary>
        void Place(Vector2 pos, float yaw)
        {
            var R = Quaternion.Euler(0f, spawnYaw - yaw, 0f);
            var local = new Vector3(pos.x, 0f, pos.y);
            var cc = origin.GetComponent<CharacterController>();
            bool ccOn = cc != null && cc.enabled;
            if (ccOn) cc.enabled = false;
            origin.transform.rotation = R;
            var p = spawnPos - R * local;
            p.y = spawnPos.y;
            origin.transform.position = p;
            if (ccOn) cc.enabled = true;
            Physics.SyncTransforms();
            if (ui != null) ui.Reposition();
        }

        void Report(string msg)
        {
            LastReport = msg;
            Debug.Log("[W22Room] " + msg);
            if (ui != null) ui.Toast(msg, 6f);
        }

        static string Friendly(string blocked)
        {
            if (string.IsNullOrEmpty(blocked)) return "";
            return blocked.Replace("andar_esquerda", "lado esquerdo").Replace("andar_direita", "lado direito")
                .Replace("bancada_centro", "centro da bancada").Replace("bancada_esquerda", "ponta esquerda da bancada")
                .Replace("bancada_direita", "ponta direita da bancada").Replace("estacao", "estação (atrás)")
                .Replace("console", "console (atrás, à esquerda)").Replace("corpo", "onde você fica");
        }
    }
}
