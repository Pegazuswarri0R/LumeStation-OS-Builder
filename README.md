# 🎮 LumeStation OS Builder

<p align="center">
  <strong>Versão atual:</strong> <code>v1.0.1</code> · <strong>Criado por:</strong> <code>Pegazuswarri0R</code> · <strong>Licença:</strong> MIT
</p>

Criador oficial de **Dual Boot Gaming (VHDX sem formatar)** e **ISO / Pendrive Customizado** para transformar uma instalação limpa do Windows 10/11 no **LumeStation OS** — um sistema operacional dedicado exclusivamente para jogar (estilo console/SteamOS), mantendo o Windows principal da sua família/trabalho **100% intacto e separado**!

---

## 📦 Download & Requisitos
1. Baixe **`LumeStation-OS-Builder-v1.0.1-Portable-win-x64.zip`** na aba **Releases**.
2. Extraia em qualquer pasta e execute **`LumeStationOSBuilder.exe`** (requer privilégios de Administrador para `DISM` e `bcdedit`).
3. Forneça sua **ISO oficial do Windows 10/11** baixada diretamente da Microsoft (Pro, Enterprise ou Education para Dual Boot VHDX; qualquer edição para ISO/Pendrive).

---

## ✨ Principais Recursos (`v1.0.1`)

### ⚡ 1. Dual Boot Gaming via VHDX (Sem Formatar e Sem Reparticionar!)
- Cria um disco virtual nativo (`LumeStationOS.vhdx`) em qualquer SSD livre usando `DISM /Apply-Image` — **0 risco para suas partições existentes**.
- **Injeção segura somente de GPU física (Zero BSOD `NDIS.SYS`):** isola e injeta exclusivamente os drivers de vídeo físico (NVIDIA / AMD / Intel) direto do DriverStore do host, descartando drivers de VPN/antivírus/rede virtual que causam tela azul em outro Windows.
- **Ativação ao vivo no 1º boot (`Install-Gaming-Essentials.ps1`):** ativa automaticamente a GPU via `pnputil`, instala **Microsoft Visual C++ 2015–2022 (x64/x86)** e **DirectX End-User Runtime**, libera **ETW (`S-1-5-32-559`)** para FPS sem Admin e configura o **LumeStation** como Shell oficial do sistema (`--console-os --shell-mode`, sem `explorer.exe`).
- **Otimização Gaming reversível e compatível com tudo:** remove bloatware (Widgets, Copilot, OneDrive, telemetria) mantendo 100% de compatibilidade com **DirectX 12, Vulkan, DLSS/Frame Gen, Anti-Cheats, Steam, Epic, GOG, Xbox Game Pass, Recomps e Quick Resume S4**.
- **100% Reversível:** faz backup automático do BCD antes de alterar o boot e permite remover o LumeStation OS em 1 clique.

### 💿 2. Gerador de ISO / Pendrive Customizado (`autounattend.xml` + `$OEM$`)
- Cria uma mídia completa do **LumeStation OS** para instalar em uma partição dedicada do SSD ou em outro PC/Portátil Windows (com opções de bypass de TPM/Secure Boot/Conta Microsoft).

### 🔀 3. Gerenciador de Dual Boot, Auditoria Forense & Migração Inteligente
- **Gerenciador BCD real:** lista as entradas do boot, define sistema padrão, tempo do menu e **Reiniciar no LumeStation OS (1x)**.
- **Atualizar LumeStation dentro do VHDX (Sem Reiniciar):** atualiza o executável, sincroniza todas as configurações, capas, ferramentas (`OBS`, `FFmpeg/FFprobe`, `HandBrake`, `PresentMon`, `MFG Super Motion + Shaders`), converte atalhos `.lnk`, ativa **`PawnIO` WHQL** para temperatura/consumo nativo de CPU (e visor digital GAMDIAS!) e exporta logins WebView2 oficialmente via `CoreWebView2.CookieManager` — tudo seguido de um **Checklist de Prontidão de 9 pontos**.
- **Auditoria Forense de Saúde (7 pontos):** verifica offline GPU/Vulkan, VC++, DirectX, WebView2, Pagefile, LumeStation/Data e logs de crash antes mesmo de reiniciar.

---

## 🙌 Agradecimentos — Beta Testers
Um agradecimento especial aos Beta Testers que ajudaram a testar e lapidar o ecossistema LumeStation:
**`JuniorThrash` · `Edu_Barros` · `~[R]afa[XSS]` · `Manobiro` · `MasterDee`**

---

## 📜 Aviso Legal
O **LumeStation OS Builder** é 100% Open-Source (**Licença MIT**) e **não redistribui arquivos, chaves ou imagens do Windows**. O usuário fornece a própria ISO oficial da Microsoft.

---
*Criado por **Pegazuswarri0R** · Projeto irmão de [LumeStation](https://github.com/Pegazuswarri0R/LumeStation)*
