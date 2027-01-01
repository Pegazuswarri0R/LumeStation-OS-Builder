# Changelog — LumeStation OS Builder

Registro oficial de versões e melhorias do **LumeStation OS Builder**.

---

## [v1.0.1] — 2027-01-01

### 🔧 Correções Críticas de Boot em Modo Console OS
- **Corrigido bug de aspas do PowerShell 5.1 ao gravar `Winlogon\Shell` (`PayloadGeneratorService.cs`):** substituído o antigo `reg add ... /d '""C:\LumeStation\LumeStation.exe"" ...'` por `Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows NT\CurrentVersion\Winlogon' -Name 'Shell' -Value 'C:\LumeStation\LumeStation.exe --console-os --shell-mode'` nos 3 pontos de configuração (`Install-CpuSensor-Live.ps1`, `Install-Gaming-Essentials.ps1` e `FirstLogon-LumeOS.ps1`). Isso elimina o erro em que as aspas eram perdidas pelo PowerShell 5.1 e o Windows caía de volta no `explorer.exe` tradicional em vez de iniciar direto no LumeStation.
- **Reforço automático do Modo Shell durante atualizações do VHDX (`VhdxBuilderService.cs`):** ao clicar em **"Atualizar LumeStation dentro do VHDX (Sem Reiniciar)"**, o novo passo `EnsureVhdxShellModeEnforcedAsync` carrega offline o `NTUSER.DAT` de cada perfil dentro do VHDX e garante que `Winlogon\Shell` aponte corretamente para `LumeOS-ShellBoot.cmd` (quando há setup pendente) ou diretamente para `C:\LumeStation\LumeStation.exe --console-os --shell-mode`.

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
