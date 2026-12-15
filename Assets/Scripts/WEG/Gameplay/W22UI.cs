using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.UI;

namespace WEG.W22
{
    /// <summary>
    /// Interface do simulador construída em tempo de execução: HUD com cronômetro que segue a cabeça
    /// (RF13, RNF de conforto) e painel flutuante com abas (RF10 a RF12), início e resultado (RF16).
    /// </summary>
    public class W22UI : MonoBehaviour
    {
        [Tooltip("Posição do painel flutuante quando não há cabeça rastreada.")]
        public Vector3 panelPosition = new Vector3(0f, 1.48f, 1.12f);
        public float panelTilt = 8f;
        [Tooltip("O painel aparece à frente de onde o usuário está olhando (bancada ou linha).")]
        public bool panelInFrontOfUser = true;
        [Tooltip("Distância (m) do painel interativo à frente da cabeça. Deve ficar antes do motor para não ser encoberto por ele.")]
        public float panelDistance = 0.55f;
        [Tooltip("Distância (m) à frente da cabeça em que o menu (A + B do controle direito) abre.")]
        public float menuDistance = 0.8f;
        public float menuTilt = 8f;
        [Tooltip("Deslocamento vertical adicional (m) aplicado ao painel de início/dificuldade e ao menu de pausa.")]
        public float uiVerticalOffset = 0.25f;

        static readonly Color PanelBg = new Color(0.07f, 0.09f, 0.12f, 0.96f);
        static readonly Color Accent = new Color(0.18f, 0.35f, 0.47f, 1f); // azul RAL 5009 clareado
        static readonly Color TabIdle = new Color(0.16f, 0.19f, 0.23f, 1f);
        static readonly Color TextMain = new Color(0.93f, 0.95f, 0.97f, 1f);
        static readonly Color TextSoft = new Color(0.70f, 0.75f, 0.80f, 1f);
        static readonly Color TextOff = new Color(0.70f, 0.75f, 0.80f, 0.55f); // rótulo de botão do menu desabilitado

        // Medidas do menu (px do canvas, escala 0,001 m/px): botões empilhados de baixo para cima.
        const float MenuButtonW = 640f, MenuButtonH = 96f, MenuGap = 16f, MenuMargin = 28f, MenuHeader = 100f;

        Transform head;
        RectTransform hudRoot;
        TextMeshProUGUI hudTime, hudScore, hudStep;

        GameObject panel;
        TextMeshProUGUI panelTitle, panelBody;
        readonly List<Button> tabButtons = new List<Button>();
        readonly List<string> tabContents = new List<string>();
        Button primaryButton, secondaryButton;
        TextMeshProUGUI primaryLabel, secondaryLabel;
        Action onPrimary, onSecondary;
        readonly List<Button> choiceButtons = new List<Button>();
        Action<int> onChoice;
        int hudSeconds = -1, hudScoreValue = int.MinValue;
        string hudStepText;
        GameObject toast;
        TextMeshProUGUI toastText;
        float toastUntil;

        // Menu (A + B): canvas próprio. O painel único guarda os callbacks da etapa e da inspeção e seria sobrescrito.
        GameObject menu;
        RectTransform menuRt;
        TextMeshProUGUI menuTitle, menuBody;
        readonly List<Button> menuButtons = new List<Button>();
        readonly List<TextMeshProUGUI> menuLabels = new List<TextMeshProUGUI>();
        Action<int> onMenuPick;
        TrackedDeviceGraphicRaycaster panelRaycaster;

        public bool PanelOpen => panel != null && panel.activeSelf;
        public bool MenuOpen => menu != null && menu.activeSelf;
        public bool AnyInteractiveUiOpen => PanelOpen || MenuOpen;

        /// <summary>Painel ou menu aberto: o cronômetro pode pausar e ENVIAR, VOLTAR e a parafusadeira ficam bloqueados.</summary>
        public bool Blocking => PanelOpen || MenuOpen;

        public void Build(Transform headTransform)
        {
            head = headTransform;
            EnsureEventSystem();
            BuildHud();
            BuildPanel();
            BuildMenu();
            HidePanel();
        }

        // ---------------------------------------------------------------- HUD
        void BuildHud()
        {
            var canvas = NewCanvas("HUD_Cronometro", new Vector2(640, 96), 0.001f);
            hudRoot = canvas.GetComponent<RectTransform>();
            var bg = NewImage("Fundo", hudRoot, new Color(0.05f, 0.06f, 0.08f, 0.8f));
            Stretch(bg.rectTransform, 0, 0, 0, 0);
            hudTime = NewText("Tempo", hudRoot, "00:00", 38, TextMain, TextAlignmentOptions.MidlineLeft);
            hudTime.lineSpacing = -25f;
            Place(hudTime.rectTransform, 0f, 0.24f, 20, 0);
            hudStep = NewText("Etapa", hudRoot, "", 24, TextSoft, TextAlignmentOptions.Center);
            hudStep.enableAutoSizing = true;
            hudStep.fontSizeMin = 16;
            hudStep.fontSizeMax = 24;
            Place(hudStep.rectTransform, 0.24f, 0.78f, 6, 6);
            hudScore = NewText("Pontos", hudRoot, "1000", 38, TextMain, TextAlignmentOptions.MidlineRight);
            hudScore.lineSpacing = -25f;
            Place(hudScore.rectTransform, 0.78f, 1f, 0, 20);
            // Aviso rápido logo abaixo do HUD (etapa concluída, peça devolvida, pedido chegando).
            var tb = NewImage("Aviso", hudRoot, new Color(0.10f, 0.30f, 0.18f, 0.92f));
            Anchor(tb.rectTransform, new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, -78), new Vector2(0, -8));
            toast = tb.gameObject;
            toastText = NewText("Texto", tb.rectTransform, "", 26, TextMain, TextAlignmentOptions.Center);
            toastText.enableAutoSizing = true;
            toastText.fontSizeMin = 16;
            toastText.fontSizeMax = 26;
            Stretch(toastText.rectTransform, 12, 4, 12, 4);
            toast.SetActive(false);
            // Sem colisão com raios: o HUD não é interativo.
            var cg = canvas.gameObject.AddComponent<CanvasGroup>();
            cg.interactable = false;
            cg.blocksRaycasts = false;
        }

        public void UpdateHud(float seconds, int score, string step)
        {
            // Só refaz o texto quando muda (evita lixo de memória e travadas a cada quadro).
            int total = Mathf.FloorToInt(seconds);
            if (total != hudSeconds)
            {
                hudSeconds = total;
                hudTime.text = $"<size=50%><color=#A9B4C0>TEMPO</color></size>\n{total / 60:00}:{total % 60:00}";
            }
            if (score != hudScoreValue)
            {
                hudScoreValue = score;
                hudScore.text = $"<size=50%><color=#A9B4C0>PONTOS</color></size>\n{score}";
            }
            if (step != hudStepText)
            {
                hudStepText = step;
                hudStep.text = step;
            }
        }

        /// <summary>Mensagem curta sob o HUD, some sozinha.</summary>
        public void Toast(string message, float seconds = 3f)
        {
            if (toast == null) return;
            toastText.text = message;
            toast.SetActive(true);
            toastUntil = Time.unscaledTime + seconds;
        }

        void LateUpdate()
        {
            if (toast != null && toast.activeSelf && Time.unscaledTime > toastUntil) toast.SetActive(false);
            if (head == null || hudRoot == null) return;
            // Segue a cabeça com atraso leve (RNF: evita HUD rigidamente preso à tela).
            var fwd = Vector3.ProjectOnPlane(head.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = head.up;
            fwd.Normalize();
            var target = head.position + fwd * 1.1f + Vector3.up * 0.34f;
            float k = 1f - Mathf.Exp(-4f * Time.unscaledDeltaTime);
            hudRoot.position = Vector3.Lerp(hudRoot.position, target, k);
            var look = Quaternion.LookRotation(hudRoot.position - head.position, Vector3.up);
            hudRoot.rotation = Quaternion.Slerp(hudRoot.rotation, look, k);
        }

        // ---------------------------------------------------------------- painel
        void BuildPanel()
        {
            var canvas = NewCanvas("Painel_Didatico", new Vector2(980, 600), 0.001f);
            panel = canvas.gameObject;
            panelRaycaster = canvas.GetComponent<TrackedDeviceGraphicRaycaster>();
            var rt = canvas.GetComponent<RectTransform>();
            rt.position = panelPosition;
            rt.rotation = Quaternion.Euler(panelTilt, 0, 0);
            var bg = NewImage("Fundo", rt, PanelBg);
            Stretch(bg.rectTransform, 0, 0, 0, 0);
            var bar = NewImage("Faixa", rt, Accent);
            bar.rectTransform.anchorMin = new Vector2(0, 1);
            bar.rectTransform.anchorMax = new Vector2(1, 1);
            bar.rectTransform.offsetMin = new Vector2(0, -10);
            bar.rectTransform.offsetMax = Vector2.zero;

            panelTitle = NewText("Titulo", rt, "", 40, TextMain, TextAlignmentOptions.MidlineLeft);
            panelTitle.fontStyle = FontStyles.Bold;
            panelTitle.enableAutoSizing = true;
            panelTitle.fontSizeMin = 26;
            panelTitle.fontSizeMax = 40;
            panelTitle.overflowMode = TextOverflowModes.Ellipsis;
            Anchor(panelTitle.rectTransform, new Vector2(0, 1), new Vector2(1, 1), new Vector2(40, -88), new Vector2(-40, -24));

            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                var b = NewButton($"Aba_{i}", rt, "", 24, TabIdle);
                Anchor((RectTransform)b.transform, new Vector2(0, 1), new Vector2(0, 1),
                    new Vector2(40 + i * 300, -150), new Vector2(40 + i * 300 + 290, -100));
                b.onClick.AddListener(() => SelectTab(idx));
                tabButtons.Add(b);
            }

            panelBody = NewText("Conteudo", rt, "", 32, TextMain, TextAlignmentOptions.TopLeft);
            panelBody.enableAutoSizing = true;
            panelBody.fontSizeMin = 22;
            panelBody.fontSizeMax = 32;
            Anchor(panelBody.rectTransform, new Vector2(0, 0), new Vector2(1, 1), new Vector2(40, 110), new Vector2(-40, -170));

            primaryButton = NewButton("Botao_Principal", rt, "Continuar", 32, Accent);
            Anchor((RectTransform)primaryButton.transform, new Vector2(1, 0), new Vector2(1, 0), new Vector2(-340, 28), new Vector2(-40, 92));
            primaryLabel = primaryButton.GetComponentInChildren<TextMeshProUGUI>();
            primaryButton.onClick.AddListener(() =>
            {
                var cb = onPrimary;
                HidePanel();
                cb?.Invoke();
            });

            // Botões de escolha (ex.: nível de dificuldade), lado a lado na parte de baixo.
            for (int i = 0; i < 3; i++)
            {
                int idx = i;
                var cb = NewButton($"Escolha_{i}", rt, "", 32, i == 1 ? Accent : TabIdle);
                Anchor((RectTransform)cb.transform, new Vector2(0, 0), new Vector2(0, 0),
                    new Vector2(40 + i * 305, 28), new Vector2(40 + i * 305 + 285, 100));
                cb.onClick.AddListener(() =>
                {
                    var f = onChoice;
                    HidePanel();
                    f?.Invoke(idx);
                });
                cb.gameObject.SetActive(false);
                choiceButtons.Add(cb);
            }

            secondaryButton = NewButton("Botao_Secundario", rt, "Voltar", 30, TabIdle);
            Anchor((RectTransform)secondaryButton.transform, new Vector2(1, 0), new Vector2(1, 0), new Vector2(-660, 28), new Vector2(-360, 92));
            secondaryLabel = secondaryButton.GetComponentInChildren<TextMeshProUGUI>();
            secondaryButton.onClick.AddListener(() =>
            {
                var cb = onSecondary;
                HidePanel();
                cb?.Invoke();
            });
        }

        /// <summary>
        /// Mostra o painel. tabs = pares (nome da aba, conteúdo); null ou vazio = sem abas.
        /// secondaryLabel opcional cria um segundo botão (ex.: "Continuar montando").
        /// </summary>
        /// <summary>Painel com até 3 opções lado a lado (ex.: Fácil, Médio, Difícil).</summary>
        public void ShowChoice(string title, string body, IList<string> options, Action<int> onChosen)
        {
            ShowPanel(title, null, body, "", null);
            primaryButton.gameObject.SetActive(false);
            secondaryButton.gameObject.SetActive(false);
            for (int i = 0; i < choiceButtons.Count; i++)
            {
                bool has = i < options.Count;
                choiceButtons[i].gameObject.SetActive(has);
                if (has) choiceButtons[i].GetComponentInChildren<TextMeshProUGUI>().text = options[i];
            }
            onChoice = onChosen;
        }

        public void ShowPanel(string title, IList<KeyValuePair<string, string>> tabs, string body, string buttonLabel, Action onButton,
            string secondaryText = null, Action onSecondaryButton = null)
        {
            PlacePanel();
            foreach (var cb in choiceButtons) cb.gameObject.SetActive(false);
            onChoice = null;
            primaryButton.gameObject.SetActive(true);
            secondaryButton.gameObject.SetActive(!string.IsNullOrEmpty(secondaryText));
            secondaryLabel.text = secondaryText ?? "";
            onSecondary = onSecondaryButton;
            panelTitle.text = title;
            tabContents.Clear();
            for (int i = 0; i < tabButtons.Count; i++)
            {
                bool has = tabs != null && i < tabs.Count;
                tabButtons[i].gameObject.SetActive(has);
                if (has)
                {
                    tabButtons[i].GetComponentInChildren<TextMeshProUGUI>().text = tabs[i].Key;
                    tabContents.Add(tabs[i].Value);
                }
            }
            var bodyRt = panelBody.rectTransform;
            bodyRt.offsetMax = new Vector2(-40, tabContents.Count > 0 ? -170 : -110);
            if (tabContents.Count > 0) SelectTab(0);
            else panelBody.text = body;
            primaryLabel.text = buttonLabel;
            onPrimary = onButton;
            panel.SetActive(true);
        }

        /// <summary>Coloca de novo o painel aberto na frente da pessoa (ex.: depois de ajustar a oficina à sala).</summary>
        public void Reposition()
        {
            if (PanelOpen) PlacePanel();
            if (MenuOpen) PlaceMenu();
        }

        /// <summary>
        /// Mantem o painel aberto na frente da cabeca enquanto o botao Meta e segurado.
        /// Ao soltar, a ultima posicao permanece fixa no mundo.
        /// </summary>
        public void RedirectOpenUi()
        {
            Reposition();
        }

        public void HidePanel()
        {
            if (panel != null) panel.SetActive(false);
        }

        void PlacePanel()
        {
            var rt = panel.GetComponent<RectTransform>();
            if (!panelInFrontOfUser || head == null)
            {
                rt.position = panelPosition + Vector3.up * uiVerticalOffset;
                rt.rotation = Quaternion.Euler(panelTilt, 0, 0);
                return;
            }
            var fwd = Vector3.ProjectOnPlane(head.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            fwd.Normalize();
            var pos = head.position + fwd * panelDistance;
            pos.y = Mathf.Max(1.0f, head.position.y - 0.12f + uiVerticalOffset);
            rt.position = pos;
            rt.rotation = Quaternion.LookRotation(fwd, Vector3.up) * Quaternion.Euler(panelTilt, 0, 0);
        }

        // ---------------------------------------------------------------- menu (A + B do controle direito)
        void BuildMenu()
        {
            var canvas = NewCanvas("Menu_Pausa", new Vector2(760, 660), 0.001f);
            canvas.sortingOrder = 20; // acima do painel (10)
            menu = canvas.gameObject;
            menuRt = canvas.GetComponent<RectTransform>();
            var bg = NewImage("Fundo", menuRt, PanelBg);
            Stretch(bg.rectTransform, 0, 0, 0, 0);
            var bar = NewImage("Faixa", menuRt, Accent);
            Anchor(bar.rectTransform, new Vector2(0, 1), new Vector2(1, 1), new Vector2(0, -10), Vector2.zero);

            menuTitle = NewText("Titulo", menuRt, "", 40, TextMain, TextAlignmentOptions.MidlineLeft);
            menuTitle.fontStyle = FontStyles.Bold;
            menuTitle.enableAutoSizing = true;
            menuTitle.fontSizeMin = 26;
            menuTitle.fontSizeMax = 40;
            menuTitle.overflowMode = TextOverflowModes.Ellipsis;
            Anchor(menuTitle.rectTransform, new Vector2(0, 1), new Vector2(1, 1), new Vector2(40, -88), new Vector2(-40, -24));

            // Texto de apoio (estado do teletransporte, explicações): nunca abaixo de 26 px. A posição muda com o nº de botões.
            menuBody = NewText("Texto", menuRt, "", 30, TextMain, TextAlignmentOptions.TopLeft);
            menuBody.enableAutoSizing = true;
            menuBody.fontSizeMin = 26;
            menuBody.fontSizeMax = 30;

            // Até 4 botões verticais, criados uma vez (ShowMenu só liga, posiciona e troca o rótulo).
            for (int i = 0; i < 4; i++)
            {
                int idx = i;
                var b = NewButton($"Opcao_{i}", menuRt, "", 36, TabIdle);
                var label = b.GetComponentInChildren<TextMeshProUGUI>();
                label.enableAutoSizing = true;
                label.fontSizeMin = 30;
                label.fontSizeMax = 36;
                b.onClick.AddListener(() => PickMenu(idx));
                menuButtons.Add(b);
                menuLabels.Add(label);
            }
            HideMenu();
        }

        /// <summary>
        /// Mostra o menu com um botão por rótulo (até 4). enabled pode ser null (todos ativos); botão desabilitado fica apagado e não clica.
        /// O clique chama onPick(índice) e NÃO esconde o menu: quem chama decide (trocar de tela, fechar). Ao abrir, o menu aparece a
        /// menuDistance da cabeça e fica parado no mundo; chamar de novo com o menu aberto só troca o conteúdo.
        /// </summary>
        public void ShowMenu(string title, string body, IList<string> labels, IList<bool> enabled, Action<int> onPick)
        {
            if (menu == null) return;
            if (!MenuOpen) PlaceMenu();
            int n = labels != null ? Mathf.Min(labels.Count, menuButtons.Count) : 0;
            menuTitle.text = title;
            menuBody.text = body;
            for (int i = 0; i < menuButtons.Count; i++)
            {
                bool has = i < n;
                menuButtons[i].gameObject.SetActive(has);
                if (!has) continue;
                bool on = enabled == null || i >= enabled.Count || enabled[i];
                menuButtons[i].interactable = on;
                menuLabels[i].text = labels[i];
                menuLabels[i].color = on ? TextMain : TextOff;
                float y = MenuMargin + (n - 1 - i) * (MenuButtonH + MenuGap); // o 1º botão fica no alto, o último embaixo
                Anchor((RectTransform)menuButtons[i].transform, new Vector2(0.5f, 0), new Vector2(0.5f, 0),
                    new Vector2(-MenuButtonW * 0.5f, y), new Vector2(MenuButtonW * 0.5f, y + MenuButtonH));
            }
            // O texto ocupa o espaço entre o título e o botão de cima.
            Anchor(menuBody.rectTransform, Vector2.zero, Vector2.one,
                new Vector2(40, MenuMargin + n * (MenuButtonH + MenuGap)), new Vector2(-40, -MenuHeader));
            onMenuPick = onPick;
            // Com o menu aberto o raio não pode clicar no painel que está atrás dele.
            if (panelRaycaster != null) panelRaycaster.enabled = false;
            menu.SetActive(true);
        }

        public void HideMenu()
        {
            if (menu != null) menu.SetActive(false);
            if (panelRaycaster != null) panelRaycaster.enabled = true;
            onMenuPick = null;
        }

        void PickMenu(int index)
        {
            var cb = onMenuPick;
            cb?.Invoke(index);
        }

        void PlaceMenu()
        {
            if (head == null)
            {
                menuRt.SetPositionAndRotation(panelPosition + Vector3.up * uiVerticalOffset, Quaternion.Euler(menuTilt, 0, 0));
                return;
            }
            var fwd = Vector3.ProjectOnPlane(head.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            fwd.Normalize();
            var pos = head.position + fwd * menuDistance;
            pos.y = Mathf.Max(1.0f, head.position.y - 0.1f + uiVerticalOffset);
            menuRt.SetPositionAndRotation(pos, Quaternion.LookRotation(fwd, Vector3.up) * Quaternion.Euler(menuTilt, 0, 0));
        }

        void SelectTab(int idx)
        {
            if (idx < 0 || idx >= tabContents.Count) return;
            panelBody.text = tabContents[idx];
            for (int i = 0; i < tabButtons.Count; i++)
                tabButtons[i].GetComponent<Image>().color = i == idx ? Accent : TabIdle;
        }

        // ---------------------------------------------------------------- utilidades de UI
        static void EnsureEventSystem()
        {
            var es = FindAnyObjectByType<EventSystem>();
            if (es == null) es = new GameObject("EventSystem").AddComponent<EventSystem>();
            // Os raios dos controles precisam do XRUIInputModule (ele também aceita mouse no simulador).
            if (es.GetComponent<XRUIInputModule>() == null)
            {
                foreach (var m in es.GetComponents<BaseInputModule>()) m.enabled = false;
                es.gameObject.AddComponent<XRUIInputModule>();
            }
        }

        Canvas NewCanvas(string name, Vector2 size, float scale)
        {
            var go = new GameObject(name);
            go.transform.SetParent(transform, false);
            var canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.worldCamera = head != null ? head.GetComponent<Camera>() : Camera.main;
            canvas.sortingOrder = 10;
            go.AddComponent<TrackedDeviceGraphicRaycaster>();
            var rt = go.GetComponent<RectTransform>();
            rt.sizeDelta = size;
            rt.localScale = Vector3.one * scale;
            return canvas;
        }

        static Image NewImage(string name, Transform parent, Color c)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var img = go.AddComponent<Image>();
            img.color = c;
            return img;
        }

        static TextMeshProUGUI NewText(string name, Transform parent, string text, float size, Color c, TextAlignmentOptions align)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var t = go.AddComponent<TextMeshProUGUI>();
            t.text = text;
            t.fontSize = size;
            t.color = c;
            t.alignment = align;
            t.raycastTarget = false;
            return t;
        }

        static Button NewButton(string name, Transform parent, string label, float size, Color c)
        {
            var img = NewImage(name, parent, c);
            var b = img.gameObject.AddComponent<Button>();
            var colors = b.colors;
            colors.highlightedColor = new Color(1.15f, 1.15f, 1.15f, 1f);
            colors.pressedColor = new Color(0.8f, 0.8f, 0.8f, 1f);
            b.colors = colors;
            var t = NewText("Texto", img.transform, label, size, TextMain, TextAlignmentOptions.Center);
            Stretch(t.rectTransform, 8, 4, 8, 4);
            return b;
        }

        static void Stretch(RectTransform rt, float l, float b, float r, float t)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(l, b);
            rt.offsetMax = new Vector2(-r, -t);
        }

        static void Place(RectTransform rt, float x0, float x1, float padL, float padR)
        {
            rt.anchorMin = new Vector2(x0, 0);
            rt.anchorMax = new Vector2(x1, 1);
            rt.offsetMin = new Vector2(padL, 0);
            rt.offsetMax = new Vector2(-padR, 0);
        }

        static void Anchor(RectTransform rt, Vector2 min, Vector2 max, Vector2 offMin, Vector2 offMax)
        {
            rt.anchorMin = min;
            rt.anchorMax = max;
            rt.offsetMin = offMin;
            rt.offsetMax = offMax;
        }
    }
}
