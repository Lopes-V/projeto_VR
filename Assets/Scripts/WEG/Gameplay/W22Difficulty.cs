namespace WEG.W22
{
    public enum W22Difficulty { Facil, Medio, Dificil }

    /// <summary>
    /// Quanto o jogo ajuda em cada nível: alcance da prévia, encaixe automático, guia até o lugar,
    /// física da peça solta, exigência do lado certo e alcance da parafusadeira.
    /// </summary>
    public static class W22Assist
    {
        public static W22Difficulty Level = W22Difficulty.Medio;

        public static string Name(W22Difficulty d) =>
            d == W22Difficulty.Facil ? "Fácil" : d == W22Difficulty.Medio ? "Médio" : "Difícil";

        /// <summary>Organizar a bancada antes (no fácil ela já vem organizada).</summary>
        public static bool Organization => Level != W22Difficulty.Facil;

        /// <summary>Distância (m) em que a prévia verde aparece e soltar encaixa — no motor.</summary>
        public static float AssemblyReach => Level == W22Difficulty.Facil ? 0.30f : Level == W22Difficulty.Medio ? 0.18f : 0.10f;

        /// <summary>Idem, nas silhuetas da bancada e do painel.</summary>
        public static float OrganizationReach => Level == W22Difficulty.Facil ? 0.25f : Level == W22Difficulty.Medio ? 0.15f : 0.10f;

        /// <summary>Distância (m) em que a peça sai da mão e encaixa sozinha (0 = desligado).</summary>
        public static float AutoSnap => Level == W22Difficulty.Facil ? 0.12f : Level == W22Difficulty.Medio ? 0.06f : 0f;

        /// <summary>Mostra onde a peça na mão vai, mesmo de longe (prévia azul que fica verde ao chegar perto).</summary>
        public static bool GuideAlways => Level == W22Difficulty.Facil;

        /// <summary>Peça solta fora do lugar fica parada no ar (sem cair, sem empurrar outras).</summary>
        public static bool FloatOnRelease => Level != W22Difficulty.Dificil;

        /// <summary>Exige o lado certo da peça para encaixar (a prévia fica laranja quando virada).</summary>
        public static bool RequireOrientation => Level == W22Difficulty.Dificil;

        /// <summary>A parafusadeira aperta só de encostar no parafuso (sem apertar botão).</summary>
        public static bool AutoDrill => Level != W22Difficulty.Dificil;

        /// <summary>Tempo de aperto (multiplica o da configuração).</summary>
        public static float TightenTimeScale => Level == W22Difficulty.Facil ? 0.5f : Level == W22Difficulty.Medio ? 0.8f : 1f;

        /// <summary>Distância (m) do bit da parafusadeira ao parafuso para apertar.</summary>
        public static float ToolReach => Level == W22Difficulty.Facil ? 0.12f : Level == W22Difficulty.Medio ? 0.08f : 0.06f;

        public static string Describe(W22Difficulty d)
        {
            switch (d)
            {
                case W22Difficulty.Facil:
                    return "<b>Fácil</b> · bancada já organizada, prévia mostra onde cada peça vai, encaixe automático de longe, peça solta fica parada no ar, parafusadeira aperta só de encostar.";
                case W22Difficulty.Medio:
                    return "<b>Médio</b> · organize a bancada; prévia verde ao chegar perto, encaixe automático quase no lugar, peça solta fica parada no ar, parafusadeira aperta ao encostar.";
                default:
                    return "<b>Difícil</b> · organize a bancada; encaixe só bem perto e do lado certo, sem encaixe automático, peças com gravidade, parafusadeira com o botão lateral.";
            }
        }
    }
}
