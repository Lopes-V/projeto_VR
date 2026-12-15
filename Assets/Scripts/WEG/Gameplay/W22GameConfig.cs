using System;
using UnityEngine;

namespace WEG.W22
{
    [Serializable]
    public class W22StepInfo
    {
        public int step;
        public string title;
        [TextArea(2, 4)] public string action;
        [TextArea(2, 6)] public string parts;
        [TextArea(3, 8)] public string explanation;
    }

    /// <summary>Forma construtiva do pedido (IEC 60034-7, nomenclatura WEG).</summary>
    public enum W22Mounting
    {
        B3T,  // pés, caixa de ligação no topo
        B35T  // pés + flange FF na tampa dianteira, caixa de ligação no topo
    }

    /// <summary>Um pedido da linha: forma construtiva e pintura do motor.</summary>
    [Serializable]
    public class W22OrderSpec
    {
        public string code = "W22 132M 4 polos B3T";
        public W22Mounting mounting = W22Mounting.B3T;
        public string paintName = "Azul RAL 5009";
        public Color paint = new Color(46f / 255f, 89f / 255f, 120f / 255f);
        [TextArea(1, 3)] public string notes;
    }

    /// <summary>
    /// Parâmetros configuráveis do simulador (RNF de manutenibilidade): pontuação, tempo,
    /// tolerâncias de encaixe, textos didáticos, pedidos da linha e nota de cada motor.
    /// </summary>
    [CreateAssetMenu(menuName = "WEG/Configuração do simulador W22", fileName = "W22GameConfig")]
    public class W22GameConfig : ScriptableObject
    {
        [Header("Pontuação (seção 7 do documento)")]
        public int initialScore = 1000;
        public int orderErrorPenalty = 20;
        public int locationErrorPenalty = 40;
        [Tooltip("Tempo de referência em segundos (10 min por motor).")]
        public float referenceTime = 600f;
        [Tooltip("Desconta 1 ponto a cada N segundos acima do tempo de referência.")]
        public float timePenaltyInterval = 10f;
        public bool pauseTimerOnPanel = true;

        [Header("Classificação")]
        public int excellentMin = 900;
        public int goodMin = 700;
        public int regularMin = 400;

        [Header("Encaixe (snap)")]
        public float snapRadius = 0.10f;
        public float smallPartSnapRadius = 0.045f;
        [Tooltip("Tolerância de orientação (graus) para a peça encaixar no motor.")]
        public float orientationTolerance = 25f;
        [Tooltip("Duração da animação de encaixe (s).")]
        public float snapAnimTime = 0.12f;

        [Header("Aperto dos parafusos")]
        [Tooltip("Segundos segurando o gatilho com a ferramenta no parafuso.")]
        public float tightenTime = 1.2f;

        [Header("Linha de produção")]
        [Tooltip("Pedidos em sequência. O 1º é o motor organizado na bancada (use o padrão B3T azul).")]
        public W22OrderSpec[] orders;
        [Tooltip("Quantos motores o turno tem.")]
        public int ordersPerShift = 3;
        [Tooltip("Painel didático a cada etapa em todos os motores (falso: só no 1º; nos seguintes, aviso rápido).")]
        public bool didacticPanelsEveryMotor = false;
        [Tooltip("Velocidade da esteira (m/s).")]
        public float conveyorSpeed = 0.7f;
        [Tooltip("Parafusos a mais no kit, além dos necessários.")]
        public int extraScrewsInKit = 2;
        [Tooltip("O kit traz também a tampa dianteira da outra forma construtiva (teste de identificação).")]
        public bool kitIncludesWrongVariant = true;
        [Tooltip("Peças distratoras sorteadas para cada kit.")]
        public int kitDistractors = 1;

        [Header("Nota do motor na inspeção (0 a 10)")]
        public float gradeMissingPart = 1.5f;
        public float gradeMissingScrew = 0.25f;
        public float gradeLooseScrew = 0.25f;
        public float gradeOrderError = 0.2f;
        public float gradePlaceError = 0.4f;
        [Tooltip("Tempo de referência por motor (s), contado do início da montagem até o envio.")]
        public float motorReferenceTime = 420f;
        [Tooltip("Desconto na nota a cada 10 s acima do tempo de referência.")]
        public float gradeTimePenaltyPer10s = 0.05f;
        public float approvedMin = 7f;
        public float excellentGradeMin = 9f;

        [Header("Reinício")]
        [Tooltip("Ao reiniciar só o motor atual. Verdadeiro: os erros de ordem e de local já cometidos neste motor continuam descontando (como no botão VOLTAR). Falso: os erros deste motor são zerados (e devolvidos à pontuação) e a contagem de tempo do motor recomeça. O cronômetro geral continua correndo nos dois casos.")]
        public bool restartMotorKeepsPenalties = true;

        [Header("Física")]
        [Tooltip("Peça solta abaixo desta altura (m) volta ao lugar depois do atraso.")]
        public float respawnBelowY = 0.12f;
        public float respawnDelay = 2.5f;
        [Tooltip("Chão (m): a peça na mão não passa daqui para baixo. As paredes continuam atravessáveis na mão.")]
        public float heldFloorY = 0f;
        [Tooltip("Teto (m): a peça na mão não passa daqui para cima (sala de 3,6 m, ver W22WorkshopGenerator).")]
        public float heldCeilingY = 3.6f;

        [Header("Materiais")]
        [Tooltip("Pintura padrão das peças (trocada pela cor do pedido).")]
        public Material paintMaterial;
        [Tooltip("Material translúcido da prévia de encaixe.")]
        public Material ghostMaterial;

        [Tooltip("Versão dos textos/valores gerados (usada pelo gerador para atualizar).")]
        public int dataVersion = 1;

        [Header("Etapas de montagem")]
        public W22StepInfo[] steps;

        public W22StepInfo GetStep(int step)
        {
            if (steps == null) return null;
            foreach (var s in steps) if (s.step == step) return s;
            return null;
        }

        public W22OrderSpec GetOrder(int index)
        {
            if (orders == null || orders.Length == 0) return new W22OrderSpec();
            return orders[Mathf.Abs(index) % orders.Length];
        }

        public string Classify(int score)
        {
            if (score >= excellentMin) return "Excelente";
            if (score >= goodMin) return "Bom";
            if (score >= regularMin) return "Regular";
            return "Precisa praticar";
        }

        public string GradeVerdict(float grade)
        {
            if (grade >= excellentGradeMin) return "Aprovado · Excelente";
            if (grade >= approvedMin) return "Aprovado";
            return "Reprovado · retrabalho";
        }
    }
}
