using System.Collections.Generic;
using UnityEngine;

namespace WEG.W22
{
    /// <summary>
    /// Escolhe onde a oficina fica na sala real (posição e giro no chão), para que as zonas de trabalho
    /// caiam em área livre: sem móveis, sem paredes e dentro do piso mapeado pelo Quest.
    /// Geometria 2D no plano do chão (x, z), no espaço do XR Origin. Sem Unity além de Vector2/Mathf.
    /// </summary>
    public static class W22RoomSolver
    {
        /// <summary>Obstáculo: contorno convexo no chão. tall = alto o bastante para atrapalhar as mãos sobre a bancada.</summary>
        public struct Obstacle
        {
            public Vector2[] quad;
            public bool tall;
            public Vector2 min, max;

            public Obstacle(Vector2[] q, bool isTall)
            {
                quad = q;
                tall = isTall;
                min = max = q[0];
                foreach (var p in q) { min = Vector2.Min(min, p); max = Vector2.Max(max, p); }
            }
        }

        /// <summary>Zona de trabalho no referencial da oficina (x à direita, z à frente do jogador em pé).</summary>
        public struct Zone
        {
            public string name;
            public Rect rect;
            public float weight;
            public bool body; // o corpo passa aqui: qualquer obstáculo atrapalha (não só os altos)

            public Zone(string n, float xMin, float xMax, float zMin, float zMax, float w, bool isBody)
            {
                name = n;
                rect = Rect.MinMaxRect(xMin, zMin, xMax, zMax);
                weight = w;
                body = isBody;
            }
        }

        /// <summary>Zonas medidas na cena WEG_Oficina (jogador em pé na origem, bancada à frente, estação atrás).</summary>
        public static readonly Zone[] Zones =
        {
            new Zone("corpo", -0.40f, 0.40f, -0.35f, 0.40f, 100f, true),
            new Zone("andar_esquerda", -1.30f, -0.40f, -0.30f, 0.40f, 20f, true),
            new Zone("andar_direita", 0.40f, 1.30f, -0.30f, 0.40f, 20f, true),
            new Zone("bancada_centro", -0.60f, 0.60f, 0.40f, 1.00f, 30f, false),
            new Zone("bancada_esquerda", -1.50f, -0.60f, 0.40f, 1.00f, 10f, false),
            new Zone("bancada_direita", 0.60f, 1.50f, 0.40f, 1.00f, 10f, false),
            new Zone("estacao", -0.85f, 0.75f, -1.10f, -0.35f, 30f, false),
            new Zone("console", -1.15f, -0.75f, -0.45f, -0.05f, 10f, false),
        };

        public static float MaxScore
        {
            get { float s = 0f; foreach (var z in Zones) s += z.weight; return s; }
        }

        public struct Result
        {
            public bool found;
            public Vector2 position; // onde fica o ponto em pé da oficina (espaço do XR Origin)
            public float yaw;        // giro (graus) da frente da oficina (+z) no espaço do XR Origin
            public float score, maxScore;
            public string blocked;   // zonas que não ficaram livres
        }

        /// <summary>
        /// Busca em grade ao redor do usuário (posição e giro). floor = contorno do piso (pode ser nulo).
        /// userYaw: para onde o usuário olha (graus), preferido quando empata.
        /// </summary>
        public static Result Solve(Vector2 user, float userYaw, IList<Obstacle> obstacles, IList<Vector2> floor,
            float radius = 1.5f, float step = 0.25f, float yawStep = 15f)
        {
            var best = new Result { found = false, score = float.MinValue, maxScore = MaxScore };
            float bestRank = float.MinValue;
            var quad = new Vector2[4];
            int n = Mathf.CeilToInt(radius / step);
            for (int ix = -n; ix <= n; ix++)
            for (int iz = -n; iz <= n; iz++)
            {
                var pos = user + new Vector2(ix * step, iz * step);
                float dist = Vector2.Distance(pos, user);
                if (dist > radius + 1e-3f) continue;
                for (float yaw = 0f; yaw < 360f; yaw += yawStep)
                {
                    float score = 0f;
                    foreach (var z in Zones)
                    {
                        ZoneQuad(z.rect, pos, yaw, quad);
                        if (Free(quad, z.body, obstacles, floor)) score += z.weight;
                    }
                    // Prefere: mais zonas livres, perto de onde a pessoa está e olhando para onde ela olha.
                    float rank = score - dist * 15f - Mathf.Abs(Mathf.DeltaAngle(yaw, userYaw)) * 0.05f;
                    if (rank > bestRank)
                    {
                        bestRank = rank;
                        best.found = true;
                        best.position = pos;
                        best.yaw = yaw;
                        best.score = score;
                    }
                }
            }
            if (best.found)
            {
                var names = new List<string>();
                foreach (var z in Zones)
                {
                    ZoneQuad(z.rect, best.position, best.yaw, quad);
                    if (!Free(quad, z.body, obstacles, floor)) names.Add(z.name);
                }
                best.blocked = string.Join(", ", names);
            }
            return best;
        }

        /// <summary>Retângulo da zona levado para o chão da sala (posição + giro).</summary>
        public static void ZoneQuad(Rect r, Vector2 pos, float yaw, Vector2[] outQuad)
        {
            float rad = yaw * Mathf.Deg2Rad;
            float s = Mathf.Sin(rad), c = Mathf.Cos(rad);
            outQuad[0] = Map(r.xMin, r.yMin, pos, s, c);
            outQuad[1] = Map(r.xMax, r.yMin, pos, s, c);
            outQuad[2] = Map(r.xMax, r.yMax, pos, s, c);
            outQuad[3] = Map(r.xMin, r.yMax, pos, s, c);
        }

        // Giro em torno do eixo vertical, igual a Quaternion.Euler(0, yaw, 0) aplicado a (x, 0, z).
        static Vector2 Map(float x, float z, Vector2 pos, float s, float c) =>
            new Vector2(pos.x + x * c + z * s, pos.y - x * s + z * c);

        static bool Free(Vector2[] quad, bool body, IList<Obstacle> obstacles, IList<Vector2> floor)
        {
            if (floor != null && floor.Count >= 3)
                foreach (var p in quad)
                    if (!Inside(p, floor)) return false;
            Vector2 min = quad[0], max = quad[0];
            for (int i = 1; i < 4; i++) { min = Vector2.Min(min, quad[i]); max = Vector2.Max(max, quad[i]); }
            foreach (var o in obstacles)
            {
                if (!body && !o.tall) continue;
                if (o.max.x < min.x || o.min.x > max.x || o.max.y < min.y || o.min.y > max.y) continue;
                if (Overlap(quad, o.quad)) return false;
            }
            return true;
        }

        /// <summary>Teste de eixos separadores entre dois polígonos convexos.</summary>
        public static bool Overlap(Vector2[] a, Vector2[] b) => !Separated(a, b) && !Separated(b, a);

        static bool Separated(Vector2[] a, Vector2[] b)
        {
            for (int i = 0; i < a.Length; i++)
            {
                var e = a[(i + 1) % a.Length] - a[i];
                var axis = new Vector2(-e.y, e.x);
                if (axis.sqrMagnitude < 1e-10f) continue;
                Project(a, axis, out float a0, out float a1);
                Project(b, axis, out float b0, out float b1);
                if (a1 < b0 || b1 < a0) return true;
            }
            return false;
        }

        static void Project(Vector2[] poly, Vector2 axis, out float min, out float max)
        {
            min = max = Vector2.Dot(poly[0], axis);
            for (int i = 1; i < poly.Length; i++)
            {
                float d = Vector2.Dot(poly[i], axis);
                if (d < min) min = d;
                if (d > max) max = d;
            }
        }

        /// <summary>Ponto dentro do polígono (pode ser côncavo).</summary>
        public static bool Inside(Vector2 p, IList<Vector2> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                var a = poly[i];
                var b = poly[j];
                if ((a.y > p.y) != (b.y > p.y) && p.x < (b.x - a.x) * (p.y - a.y) / (b.y - a.y) + a.x)
                    inside = !inside;
            }
            return inside;
        }

        /// <summary>Retângulo orientado no chão: centro, meia-largura/meia-profundidade e direção "direita".</summary>
        public static Vector2[] Box(Vector2 center, Vector2 right, float halfW, float halfD)
        {
            right = right.sqrMagnitude > 1e-8f ? right.normalized : Vector2.right;
            var fwd = new Vector2(-right.y, right.x);
            return new[]
            {
                center - right * halfW - fwd * halfD,
                center + right * halfW - fwd * halfD,
                center + right * halfW + fwd * halfD,
                center - right * halfW + fwd * halfD,
            };
        }
    }
}
