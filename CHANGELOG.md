# Changelog — LumeStation OS Builder

Registro oficial de versões e melhorias do **LumeStation OS Builder**.

---

## [v1.0.0] — 2026-12-31

### 🎉 Lançamento Inicial Oficial
- **⚡ Construtor de Dual Boot Gaming via VHDX (Sem Formatar):**
  - Criação de VHDX GPT/NTFS com montagem robusta (ignorando partição MSR de 16 MB), aplicação de imagem via `DISM /English`, geração de `unattend.xml` compatível com Windows 11 Build 26100/26300+, e configuração de Pagefile offline.
  - **Injeção isolada de GPU física:** captura drivers de vídeo físico (NVIDIA/AMD/Intel) diretamente do `DriverStore`, eliminando risco de BSOD `NDIS.SYS` por drivers de rede/VPN/antivírus.
  - **Ativação automática no 1º boot:** `pnputil` para GPU + instalação silenciosa dos runtimes oficiais **Visual C++ 2015–2022 (x64/x86)** e **DirectX End-User Runtime** + permissão ETW (`S-1-5-32-559`) + Shell Mode (`--console-os --shell-mode`).
- **💿 Gerador de ISO / Pendrive Customizado:** suporte a `autounattend.xml` + `$OEM$` para instalação limpa em SSD/PC dedicado ou portátil.
- **🔀 Gerenciador de Boot (BCD) & Manutenção Offline:**
  - Backup automático e restauração do BCD, ajuste de timeout/estilo do menu de boot, reinício em 1 clique para o LumeStation OS e desinstalação limpa.
  - **Atualização & Migração completa para o VHDX sem reiniciar:** espelha perfil, capas, jogos manuais (com resolução automática de atalhos `.lnk`), ponte Cross-OS, ferramentas (`OBS`, `FFmpeg/FFprobe`, `HandBrakeCLI`, `PresentMon 2.6.0`, `MFG Super Motion + Shaders DXGI`), instalador oficial WHQL **`PawnIO_setup.exe`** (sensores nativos de CPU + visor GAMDIAS) e transferência oficial de logins WebView2 via `CoreWebView2.CookieManager`.
  - **Auditoria Forense de 7 Pontos** + **Checklist de Prontidão de 9 Pontos** no log.
