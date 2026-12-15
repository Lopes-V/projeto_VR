using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

namespace WEG.W22
{
    /// <summary>
    /// Menu em VR, aberto e fechado ao apertar A e B juntos no controle direito (Quest: primaryButton + secondaryButton).
    /// Opções: reiniciar a montagem (todas, ou só o motor atual, sempre com confirmação) e ligar/desligar o teletransporte.
    /// A interface fica num canvas próprio do <see cref="W22UI"/> (o painel das etapas guarda callbacks e não pode ser reaproveitado).
    /// A combinação é lida por duas vias: Input System (vale também no XR Interaction Simulator) e UnityEngine.XR.InputDevices
    /// (a mesma leitura que o resto do jogo já usa no Quest). No Editor, a tecla F2 também abre e fecha o menu.
    /// </summary>
    public class W22Menu : MonoBehaviour
    {
        enum Page { Main, Restart, ConfirmAll, ConfirmMotor }

        /// <summary>Tempo mínimo entre duas aberturas/fechamentos pelo controle (evita abrir e fechar com um aperto só).</summary>
        const float Cooldown = 0.4f;

        const string TeleportOnText = "Teletransporte: LIGADO\nFeche o menu, empurre o analógico esquerdo para a frente, mire no chão e solte.";
        const string TeleportOffText = "Teletransporte: DESLIGADO";
        const string TeleportMissingText = "Teletransporte: indisponível";
        const string TeleportOnToast = "Teletransporte ligado: empurre o analógico esquerdo para frente, mire no chão e solte.";
        const string TeleportOffToast = "Teletransporte desligado.";
        const string RestartHelp = "Escolha o que reiniciar.";
        const string RestartUnavailable = "O motor atual só pode ser reiniciado durante a montagem.";
        const string ConfirmAllText = "Volta ao início: apaga pontuação, tempo e os motores já montados.";
        const string ConfirmMotorKeepsText = "As peças deste motor voltam ao lugar de origem e a montagem volta à etapa 1. O tempo e os erros já cometidos continuam.";
        const string ConfirmMotorClearsText = "As peças deste motor voltam ao lugar de origem e a montagem volta à etapa 1. O tempo continua correndo, mas os erros deste motor são zerados.";

        W22GameManager gm;
        W22UI ui;
        W22Locomotion loco;

        InputAction buttonA, buttonB;
        bool comboWas;
        float nextToggleTime;
        Page page;

        // Listas e delegate criados uma vez e reaproveitados em cada tela (sem alocação ao trocar de tela).
        readonly List<string> labels = new List<string>(4);
        readonly List<bool> itemEnabled = new List<bool>(4);
        Action<int> pickCallback;

        bool Ready => gm != null && ui != null;

        public void Init(W22GameManager manager, W22UI userInterface, W22Locomotion locomotion)
        {
            gm = manager;
            ui = userInterface;
            loco = locomotion;
            pickCallback = OnPick;
        }

        // ---------------------------------------------------------------- entrada
        void OnEnable()
        {
            // Mesmo estilo de caminho de W22Locomotion.SwapGrabAndActivate; vale no Quest e no XR Interaction Simulator.
            if (buttonA == null)
            {
                buttonA = new InputAction("W22 Menu A", InputActionType.Button, "<XRController>{RightHand}/{PrimaryButton}");
                buttonB = new InputAction("W22 Menu B", InputActionType.Button, "<XRController>{RightHand}/{SecondaryButton}");
            }
            buttonA.Enable();
            buttonB.Enable();
            comboWas = false;
        }

        void OnDisable()
        {
            if (buttonA != null) buttonA.Disable();
            if (buttonB != null) buttonB.Disable();
        }

        void OnDestroy()
        {
            if (buttonA != null) buttonA.Dispose();
            if (buttonB != null) buttonB.Dispose();
            buttonA = null;
            buttonB = null;
        }

        void Update()
        {
            if (!Ready) return;
            bool combo = ReadCombo();
            bool pressed = combo && !comboWas; // só a borda: segurar A + B não fica alternando
            comboWas = combo;
#if UNITY_EDITOR
            // Sem headset: F2 abre e fecha o menu (F2 não é usada nas ações do XR Interaction Simulator).
            var keyboard = Keyboard.current;
            if (keyboard != null && keyboard.f2Key.wasPressedThisFrame) pressed = true;
#endif
            if (!pressed) return;
            float now = Time.unscaledTime;
            if (now < nextToggleTime) return;
            nextToggleTime = now + Cooldown;
            Toggle();
        }

        /// <summary>A e B do controle direito apertados juntos, por qualquer uma das duas leituras. Sem alocação.</summary>
        bool ReadCombo()
        {
            if (buttonA != null && buttonA.IsPressed() && buttonB.IsPressed()) return true;
            var dev = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.RightHand);
            return dev.isValid
                && dev.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primaryButton, out bool a) && a
                && dev.TryGetFeatureValue(UnityEngine.XR.CommonUsages.secondaryButton, out bool b) && b;
        }

        /// <summary>Pulso curto no controle direito: o aviso de abrir, fechar e escolher não depende só da cor.</summary>
        static void Pulse()
        {
            var dev = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.RightHand);
            if (!dev.isValid) return;
            if (dev.TryGetHapticCapabilities(out var caps) && caps.supportsImpulse)
                dev.SendHapticImpulse(0u, 0.3f, 0.08f);
        }

        // ---------------------------------------------------------------- abrir e fechar
        public void Toggle()
        {
            if (!Ready) return;
            if (ui.MenuOpen) Close(); else Open();
        }

        /// <summary>Abre o menu na tela principal. Funciona em qualquer fase, inclusive com um painel aberto.</summary>
        public void Open()
        {
            if (!Ready || ui.MenuOpen) return;
            page = Page.Main;
            Show();
            if (!ui.MenuOpen) return;
            if (loco != null) loco.SetTeleportSuspended(true); // com o menu aberto o analógico não mira o teletransporte
            Pulse();
        }

        public void Close()
        {
            if (!Ready || !ui.MenuOpen) return;
            CloseMenu();
            Pulse();
        }

        void CloseMenu()
        {
            ui.HideMenu();
            if (loco != null) loco.SetTeleportSuspended(false);
        }

        // ---------------------------------------------------------------- telas
        void Go(Page next)
        {
            page = next;
            Show();
        }

        void Show()
        {
            labels.Clear();
            itemEnabled.Clear();
            switch (page)
            {
                case Page.Main:
                {
                    bool hasLoco = loco != null;
                    bool teleport = hasLoco && loco.TeleportEnabled;
                    labels.Add("Reiniciar montagem"); itemEnabled.Add(true);
                    labels.Add(teleport ? "Desabilitar teletransporte" : "Habilitar teletransporte"); itemEnabled.Add(hasLoco);
                    labels.Add("Comandos dos controles"); itemEnabled.Add(true);
                    labels.Add("Fechar menu"); itemEnabled.Add(true);
                    string state = !hasLoco ? TeleportMissingText : teleport ? TeleportOnText : TeleportOffText;
                    ui.ShowMenu("Menu", state, labels, itemEnabled, pickCallback);
                    break;
                }
                case Page.Restart:
                {
                    bool canMotor = gm.CanRestartCurrentMotor;
                    labels.Add("Reiniciar todas as montagens"); itemEnabled.Add(true);
                    labels.Add("Reiniciar o motor atual"); itemEnabled.Add(canMotor);
                    labels.Add("Voltar"); itemEnabled.Add(true);
                    ui.ShowMenu("Reiniciar montagem", canMotor ? RestartHelp : RestartUnavailable, labels, itemEnabled, pickCallback);
                    break;
                }
                case Page.ConfirmAll:
                    // Nas duas confirmações o botão seguro vem primeiro (no alto) e o destrutivo embaixo. Os botões ficam
                    // empilhados de baixo para cima (W22UI.ShowMenu): "Cancelar" cai no ponto de "Reiniciar o motor atual",
                    // então um segundo clique rápido no mesmo ponto não confirma nada.
                    labels.Add("Cancelar"); itemEnabled.Add(true);
                    labels.Add("Sim, reiniciar"); itemEnabled.Add(true);
                    ui.ShowMenu("Reiniciar todas as montagens", ConfirmAllText, labels, itemEnabled, pickCallback);
                    break;
                case Page.ConfirmMotor:
                {
                    bool keeps = gm.config == null || gm.config.restartMotorKeepsPenalties;
                    labels.Add("Cancelar"); itemEnabled.Add(true);
                    labels.Add("Sim, reiniciar"); itemEnabled.Add(true);
                    ui.ShowMenu("Reiniciar o motor atual", keeps ? ConfirmMotorKeepsText : ConfirmMotorClearsText, labels, itemEnabled, pickCallback);
                    break;
                }
            }
        }

        /// <summary>Clique num botão do menu (o W22UI não esconde o menu: quem decide é esta classe).</summary>
        void OnPick(int index)
        {
            if (!Ready) return;
            Pulse();
            switch (page)
            {
                case Page.Main:
                    if (index == 0) Go(Page.Restart);
                    else if (index == 1) ToggleTeleport();
                    else if (index == 2) ShowControls();
                    else CloseMenu();
                    break;
                case Page.Restart:
                    if (index == 0) Go(Page.ConfirmAll);
                    else if (index == 1)
                    {
                        // O botão fica apagado fora da montagem; se a fase mudou com o menu aberto, só redesenha.
                        if (gm.CanRestartCurrentMotor) Go(Page.ConfirmMotor); else Show();
                    }
                    else Go(Page.Main);
                    break;
                case Page.ConfirmAll:
                    if (index == 1) { CloseMenu(); gm.RestartAll(); } // 0 = Cancelar, 1 = Sim, reiniciar
                    else Go(Page.Restart);
                    break;
                case Page.ConfirmMotor:
                    if (index == 1) { CloseMenu(); gm.RestartCurrentMotor(); } // 0 = Cancelar, 1 = Sim, reiniciar
                    else Go(Page.Restart);
                    break;
            }
        }

        void ShowControls()
        {
            if (!Ready) return;
            CloseMenu();
            var tabs = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("Esquerdo",
                    "<b>CONTROLE ESQUERDO</b>\n\n" +
                    "<color=#6CC8FF>Analógico</color>\n" +
                    "Mire o teletransporte quando ele estiver ligado. Empurre para frente e solte para teletransportar.\n\n" +
                    "<color=#6CC8FF>Botão Meta / Menu</color>\n" +
                    "Segure para reposicionar este painel ou o menu A+B na frente da sua cabeça. Solte para fixar.\n\n" +
                    "<color=#6CC8FF>Gatilho</color>\n" +
                    "Pegar e soltar peças."),
                new KeyValuePair<string, string>("Direito",
                    "<b>CONTROLE DIREITO</b>\n\n" +
                    "<color=#6CC8FF>A + B juntos</color>\n" +
                    "Abrir ou fechar o menu de pausa.\n\n" +
                    "<color=#6CC8FF>Gatilho</color>\n" +
                    "Pegar e soltar peças.\n\n" +
                    "<color=#6CC8FF>Botão lateral (Grip)</color>\n" +
                    "Ativar a parafusadeira e, ao segurar uma peça, inclinar/ajustar."),
                new KeyValuePair<string, string>("Movimento",
                    "<b>MOVIMENTO E INTERAÇÃO</b>\n\n" +
                    "<color=#6CC8FF>Gatilho</color> pega a peça.\n" +
                    "<color=#6CC8FF>Grip</color> ativa a ferramenta.\n" +
                    "<color=#6CC8FF>Analógico da mão que segura</color> aproxima, afasta e gira a peça.\n\n" +
                    "Ande e vire com o corpo. Use o painel de etapas para avançar, voltar e consultar as instruções.")
            };
            ui.ShowPanel("Comandos dos controles", tabs, null, "Voltar ao menu", Open);
        }

        /// <summary>Liga ou desliga o teletransporte e avisa. O menu continua aberto para mostrar o novo estado.</summary>
        void ToggleTeleport()
        {
            if (loco == null) return;
            bool on = !loco.TeleportEnabled;
            loco.SetTeleportEnabled(on);
            ui.Toast(on ? TeleportOnToast : TeleportOffToast, 5f);
            if (ui.MenuOpen) Show();
        }

        // ---------------------------------------------------------------- testes sem headset (menu de contexto do componente, em Play Mode)
        [ContextMenu("W22 Teste: abrir ou fechar menu")]
        void TestToggleMenu()
        {
            if (!Ready) { Debug.LogWarning("[W22] Menu: ainda não inicializado (rode a cena em Play Mode)."); return; }
            Toggle();
        }

        [ContextMenu("W22 Teste: reiniciar todas (sem confirmar)")]
        void TestRestartAll()
        {
            if (!Ready) { Debug.LogWarning("[W22] Menu: ainda não inicializado (rode a cena em Play Mode)."); return; }
            if (ui.MenuOpen) CloseMenu();
            gm.RestartAll();
        }

        [ContextMenu("W22 Teste: reiniciar motor atual (sem confirmar)")]
        void TestRestartMotor()
        {
            if (!Ready) { Debug.LogWarning("[W22] Menu: ainda não inicializado (rode a cena em Play Mode)."); return; }
            if (ui.MenuOpen) CloseMenu();
            bool ok = gm.RestartCurrentMotor();
            Debug.Log("[W22] Menu: reiniciar motor atual => " + ok);
        }

        [ContextMenu("W22 Teste: alternar teletransporte")]
        void TestToggleTeleport()
        {
            if (!Ready) { Debug.LogWarning("[W22] Menu: ainda não inicializado (rode a cena em Play Mode)."); return; }
            ToggleTeleport();
        }

#if UNITY_EDITOR
        [ContextMenu("W22 Teste: teletransportar até Ancora_Linha")]
        void TestTeleportToLine()
        {
            if (!Ready || loco == null) { Debug.LogWarning("[W22] Menu: ainda não inicializado (rode a cena em Play Mode)."); return; }
            StartCoroutine(loco.TeleportSelfTest("Ancora_Linha"));
        }

        [ContextMenu("W22 Teste: teletransportar até Ancora_Bancada")]
        void TestTeleportToBench()
        {
            if (!Ready || loco == null) { Debug.LogWarning("[W22] Menu: ainda não inicializado (rode a cena em Play Mode)."); return; }
            StartCoroutine(loco.TeleportSelfTest("Ancora_Bancada"));
        }
#endif
    }
}
