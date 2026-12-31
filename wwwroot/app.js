(() => {
  const $ = (s) => document.querySelector(s);
  const pending = new Map();
  let seq = 0;

  const state = {
    probe: null,
    bcd: null,
    editions: [],
    building: false,
    lastIsoOut: ''
  };

  function invoke(cmd, payload = {}) {
    if (!window.chrome?.webview) return Promise.resolve({ ok: false, message: 'Modo preview' });
    const id = `r${++seq}`;
    return new Promise((resolve) => {
      pending.set(id, resolve);
      window.chrome.webview.postMessage({ id, cmd, payload });
    });
  }

  window.chrome?.webview?.addEventListener('message', (ev) => {
    const msg = ev.data;
    if (!msg) return;
    if (msg.type === 'response' && msg.id && pending.has(msg.id)) {
      const fn = pending.get(msg.id);
      pending.delete(msg.id);
      fn(msg.data);
    } else if (msg.type === 'event') {
      if (msg.name === 'build:progress') renderProgress(msg.data);
      else if (msg.name === 'build:log' && msg.data?.line) appendLog(msg.data.line);
    }
  });

  function esc(s) {
    return String(s ?? '').replace(/[&<>"']/g, (m) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[m]));
  }

  let toastTimer = null;
  function showToast(text) {
    const el = $('#toast');
    if (!el) return;
    el.textContent = text;
    el.classList.remove('hidden');
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.add('hidden'), 5200);
  }

  function appendLog(line) {
    const pre = $('#build-log');
    if (!pre) return;
    pre.textContent += (pre.textContent ? '\n' : '') + line;
    pre.scrollTop = pre.scrollHeight;
  }

  function renderProgress(p) {
    if (!p) return;
    if ($('#prog-stage')) $('#prog-stage').textContent = p.stage || '';
    if ($('#prog-pct')) $('#prog-pct').textContent = `${p.percent || 0}%`;
    if ($('#prog-fill')) $('#prog-fill').style.width = `${Math.max(0, Math.min(100, p.percent || 0))}%`;
    if ($('#prog-detail')) $('#prog-detail').textContent = p.detail || '';
  }

  function setBuilding(on) {
    state.building = !!on;
    $('#btn-build-vhdx').disabled = on;
    $('#btn-build-iso').disabled = on;
    $('#btn-cancel-build').classList.toggle('hidden', !on);
  }

  function renderSystemProbe(probe) {
    if (!probe) return;
    state.probe = probe;

    const pAdmin = $('#pill-admin');
    if (pAdmin) {
      pAdmin.textContent = probe.isAdmin ? '🛡️ Administrador: OK' : '⚠️ Sem Admin';
      pAdmin.className = `pill ${probe.isAdmin ? 'ok' : 'warn'}`;
    }
    if ($('#pill-fw')) $('#pill-fw').textContent = `⚙️ ${probe.firmwareType || 'UEFI'}`;
    if ($('#pill-gpu')) $('#pill-gpu').textContent = `🎮 ${probe.gpuName || 'GPU detectada'}`;
    if ($('#pill-ram')) $('#pill-ram').textContent = `🧠 ${probe.ramGb || '?'} GB RAM`;

    const pOsc = $('#pill-oscdimg');
    if (pOsc) {
      pOsc.textContent = probe.oscdimgPath ? '✅ oscdimg.exe: Pronto p/ .ISO' : '📁 Modo Pasta/USB (sem ADK)';
      pOsc.className = `pill ${probe.oscdimgPath ? 'ok' : 'warn'}`;
    }

    // Drives select
    const drvSel = $('#vhdx-drive');
    if (drvSel && Array.isArray(probe.drives)) {
      const prev = drvSel.value;
      drvSel.innerHTML = probe.drives.map((d) =>
        `<option value="${esc(d.letter)}">${esc(d.letter)}: — ${esc(d.label)} (${d.freeGb} GB livres / ${d.fileSystem})${d.existingVhdxPath ? ' [VHDX existente]' : ''}</option>`
      ).join('');
      const best = probe.drives.find((d) => d.letter !== 'C' && d.recommended) || probe.drives.find((d) => d.recommended) || probe.drives[0];
      drvSel.value = probe.drives.some((d) => d.letter === prev) ? prev : (best?.letter || 'C');
    }

    if ($('#vhdx-lume-dir') && !$('#vhdx-lume-dir').value && probe.detectedLumeStationDir) {
      $('#vhdx-lume-dir').value = probe.detectedLumeStationDir;
    }

    const box = $('#vhdx-detected-box');
    if (box) {
      const list = probe.existingVhdxFiles || [];
      box.innerHTML = list.length
        ? `✅ <strong>LumeStationOS.vhdx detectado:</strong><br>${list.map((f) => `<code>${esc(f)}</code>`).join('<br>')}`
        : `Nenhum arquivo <code>LumeStationOS.vhdx</code> encontrado ainda nos seus discos. Crie um na aba <strong>⚡ Dual Boot VHDX</strong>!`;
    }
  }

  function renderBcd(bcd) {
    if (!bcd) return;
    state.bcd = bcd;

    if ($('#bcd-timeout')) $('#bcd-timeout').value = bcd.timeoutSeconds || 10;
    $('#btn-bcd-graphical')?.classList.toggle('active', !!bcd.graphicalMenu);
    $('#btn-bcd-legacy')?.classList.toggle('active', !bcd.graphicalMenu);

    const listEl = $('#bcd-entries');
    if (listEl) {
      if (!bcd.ok) {
        listEl.innerHTML = `<div class="hint">⚠️ ${esc(bcd.error || 'Erro ao ler BCD.')}</div>`;
      } else {
        listEl.innerHTML = (bcd.entries || []).map((e) => `
          <div class="bcd-item ${e.isLumeStationOs ? 'lume' : ''}">
            <div class="bcd-meta">
              <strong>
                ${e.isLumeStationOs ? '🎮 ' : '🪟 '}${esc(e.description || e.identifier)}
                ${e.isDefault ? ' <span class="pill ok">Padrão</span>' : ''}
                ${e.isCurrent ? ' <span class="pill">Em uso agora</span>' : ''}
                ${e.isVhdx ? ' <span class="pill">VHDX</span>' : ''}
              </strong>
              <small>${esc(e.identifier)} · ${esc(e.device || '')}</small>
            </div>
            <div class="bcd-actions">
              ${!e.isCurrent ? `<button class="btn-primary compact" data-bcd-reboot="${esc(e.identifier)}">🚀 Reiniciar Aqui (1x)</button>` : ''}
              ${!e.isDefault ? `<button class="btn-ghost compact" data-bcd-def="${esc(e.identifier)}">⭐ Padrão</button>` : ''}
              ${!e.isCurrent ? `<button class="btn-danger compact" data-bcd-del="${esc(e.identifier)}">🗑</button>` : ''}
            </div>
          </div>
        `).join('') || '<div class="hint">Nenhuma entrada encontrada.</div>';

        listEl.querySelectorAll('[data-bcd-reboot]').forEach((b) => b.addEventListener('click', async () => {
          if (!confirm('Reiniciar o computador agora entrando direto nesta opção (apenas 1 vez)?')) return;
          const r = await invoke('bcd:reboot-once', { identifier: b.dataset.bcdReboot });
          showToast(r?.message || 'Reiniciando...');
        }));
        listEl.querySelectorAll('[data-bcd-def]').forEach((b) => b.addEventListener('click', async () => {
          const r = await invoke('bcd:set-default', { identifier: b.dataset.bcdDef });
          if (r?.bcd) renderBcd(r.bcd);
          showToast(r?.message || 'Atualizado!');
        }));
        listEl.querySelectorAll('[data-bcd-del]').forEach((b) => b.addEventListener('click', async () => {
          if (!confirm('Remover esta entrada do menu de boot? (Um backup automático do BCD será salvo antes.)')) return;
          const r = await invoke('bcd:delete', { identifier: b.dataset.bcdDel });
          if (r?.bcd) renderBcd(r.bcd);
          showToast(r?.message || 'Removido!');
        }));
      }
    }

    const bkpEl = $('#bcd-backups');
    if (bkpEl) {
      const files = bcd.backupFiles || [];
      bkpEl.innerHTML = files.length
        ? files.map((f) => {
            const name = f.split(/[\\/]/).pop();
            return `<div class="bcd-item"><small><code>${esc(name)}</code></small><button class="btn-ghost compact" data-bcd-restore="${esc(f)}">↩ Restaurar</button></div>`;
          }).join('')
        : '<div class="hint">Nenhum backup salvo ainda (um backup automático é criado sempre antes de alterar o boot).</div>';

      bkpEl.querySelectorAll('[data-bcd-restore]').forEach((b) => b.addEventListener('click', async () => {
        if (!confirm('Restaurar este backup do menu de boot (BCD)?')) return;
        const r = await invoke('bcd:restore', { path: b.dataset.bcdRestore });
        if (r?.bcd) renderBcd(r.bcd);
        showToast(r?.message || 'Restaurado!');
      }));
    }
  }

  function collectBuildOptions() {
    const selEd = $('#vhdx-edition');
    const idx = Number(selEd?.value || 1);
    const edObj = state.editions.find((e) => e.index === idx);
    return {
      isoPath: $('#vhdx-iso-path')?.value || $('#iso-src-path')?.value || '',
      imageIndex: idx,
      editionName: edObj?.name || '',
      targetDrive: $('#vhdx-drive')?.value || 'D',
      vhdxSizeGb: Number($('#vhdx-size')?.value || 64),
      lumeStationSourceDir: $('#vhdx-lume-dir')?.value || '',
      downloadLatestLumeStation: !!$('#chk-dl-lume')?.checked,
      accountName: $('#vhdx-user')?.value || 'LumeGamer',
      locale: 'pt-BR',
      bootEntryName: $('#vhdx-boot-name')?.value || 'LumeStation OS (Console Gaming)',
      bootTimeoutSeconds: Number($('#bcd-timeout')?.value || 10),
      makeLumeDefaultBoot: !!$('#chk-default-boot')?.checked,
      injectHostDrivers: !!$('#chk-drivers')?.checked,
      enableDebloat: !!$('#chk-debloat')?.checked,
      enableUltimatePerfAndHags: !!$('#chk-perf')?.checked,
      enableEtwFpsPermission: !!$('#chk-etw')?.checked,
      enableQuickResumeHibernate: !!$('#chk-qr')?.checked,
      enableRecompPagefile: !!$('#chk-pagefile')?.checked,
      launchLumeAsShell: !!$('#chk-shell')?.checked,
      bypassTpmAndSecureBoot: !!$('#chk-iso-bypass')?.checked,
      isoOutputDir: $('#iso-out-dir')?.value || ''
    };
  }

  async function pickAndInspectIso(targetInputSelector) {
    const pick = await invoke('dialog:pick-iso');
    if (!pick?.ok || !pick.path) return;
    if ($('#vhdx-iso-path')) $('#vhdx-iso-path').value = pick.path;
    if ($('#iso-src-path')) $('#iso-src-path').value = pick.path;
    if ($(targetInputSelector)) $(targetInputSelector).value = pick.path;

    const note = $('#iso-inspect-note');
    const sel = $('#vhdx-edition');
    if (note) note.textContent = '⏳ Montando ISO e lendo edições disponíveis via DISM...';
    if (sel) { sel.disabled = true; sel.innerHTML = '<option>Lendo edições...</option>'; }

    const res = await invoke('iso:inspect', { path: pick.path });
    const info = res?.info;
    if (!res?.ok || !info?.editions?.length) {
      if (note) note.textContent = `❌ ${info?.message || 'Não foi possível ler a ISO.'}`;
      showToast(info?.message || 'ISO inválida.');
      return;
    }

    state.editions = info.editions;
    if (sel) {
      sel.disabled = false;
      sel.innerHTML = info.editions.map((ed) =>
        `<option value="${ed.index}">[${ed.index}] ${esc(ed.name)} ${ed.vhdxCompatible ? '✅ (VHDX OK)' : '⚠️ (Home — use aba ISO)'}</option>`
      ).join('');
      const best = info.editions.find((e) => e.vhdxCompatible) || info.editions[0];
      sel.value = String(best.index);
    }
    if (note) {
      const hasPro = info.editions.some((e) => e.vhdxCompatible);
      note.innerHTML = hasPro
        ? `✅ ${info.editions.length} edições lidas (${info.imageFileType}). Edição <strong>Pro</strong> pré-selecionada para Dual Boot VHDX!`
        : `⚠️ Esta ISO possui apenas edições Home. Para Dual Boot nativo, use a aba <strong>💿 Gerador de ISO / Pendrive</strong>!`;
    }
  }

  // Tabs
  document.querySelectorAll('.tab-btn').forEach((btn) => btn.addEventListener('click', () => {
    document.querySelectorAll('.tab-btn').forEach((b) => b.classList.toggle('active', b === btn));
    const tab = btn.dataset.tab;
    document.querySelectorAll('.tab-pane').forEach((p) => p.classList.toggle('hidden', p.id !== `tab-${tab}`));
    if (tab === 'boot') {
      invoke('bcd:refresh').then((r) => {
        if (r?.probe) renderSystemProbe(r.probe);
        if (r?.bcd) renderBcd(r.bcd);
      });
    }
  }));

  // Actions
  $('#btn-ms-iso')?.addEventListener('click', () => invoke('shell:open-url', { url: 'https://www.microsoft.com/pt-br/software-download/windows11' }));
  $('#btn-pick-iso')?.addEventListener('click', () => pickAndInspectIso('#vhdx-iso-path'));
  $('#btn-iso-pick-src')?.addEventListener('click', () => pickAndInspectIso('#iso-src-path'));
  $('#btn-pick-lume-dir')?.addEventListener('click', async () => {
    const r = await invoke('dialog:pick-folder', { title: 'Selecione a pasta onde está o LumeStation.exe' });
    if (r?.ok && r.path) $('#vhdx-lume-dir').value = r.path;
  });
  $('#btn-iso-pick-out')?.addEventListener('click', async () => {
    const r = await invoke('dialog:pick-folder', { title: 'Escolha a pasta de saída para a ISO / arquivos do LumeStation OS' });
    if (r?.ok && r.path) $('#iso-out-dir').value = r.path;
  });

  $('#btn-build-vhdx')?.addEventListener('click', async () => {
    const opt = collectBuildOptions();
    if (!opt.isoPath) { showToast('Selecione primeiro a ISO oficial do Windows!'); return; }
    const edObj = state.editions.find((e) => e.index === opt.imageIndex);
    if (edObj && !edObj.vhdxCompatible) {
      if (!confirm('Atenção: o Windows Home geralmente não suporta Boot Nativo via VHDX (a Microsoft libera em Pro / Enterprise / Education). Deseja continuar mesmo assim?'))
        return;
    }
    if (!confirm(`Criar LumeStation OS (Dual Boot VHDX) em ${opt.targetDrive}:\\LumeStationOS\\LumeStationOS.vhdx?\n\nSeu Windows atual NÃO será formatado nem alterado — um backup do BCD será salvo automaticamente.`))
      return;

    $('#build-log').textContent = '';
    setBuilding(true);
    const r = await invoke('vhdx:build', opt);
    setBuilding(false);
    if (r?.probe) renderSystemProbe(r.probe);
    if (r?.bcd) renderBcd(r.bcd);
    showToast(r?.message || (r?.ok ? 'LumeStation OS pronto!' : 'Falha na construção.'));
  });

  $('#btn-build-iso')?.addEventListener('click', async () => {
    const opt = collectBuildOptions();
    opt.isoPath = $('#iso-src-path')?.value || opt.isoPath;
    opt.injectHostDrivers = !!$('#chk-iso-drivers')?.checked;
    if (!opt.isoPath) { showToast('Selecione a ISO oficial do Windows!'); return; }

    $('#build-log').textContent = '';
    setBuilding(true);
    const r = await invoke('iso:build', opt);
    setBuilding(false);
    if (r?.outputPath) {
      state.lastIsoOut = r.outputPath;
      $('#btn-open-iso-out')?.classList.remove('hidden');
    }
    showToast(r?.message || 'Processo concluído.');
  });

  $('#btn-open-iso-out')?.addEventListener('click', () => {
    if (state.lastIsoOut) invoke('shell:open-folder', { path: state.lastIsoOut });
  });

  $('#btn-cancel-build')?.addEventListener('click', async () => {
    await invoke('build:cancel');
    showToast('Cancelando operação com segurança...');
  });

  // Boot manager actions
  $('#btn-bcd-refresh')?.addEventListener('click', async () => {
    const r = await invoke('bcd:refresh');
    if (r?.probe) renderSystemProbe(r.probe);
    if (r?.bcd) renderBcd(r.bcd);
    showToast('Lista de Dual Boot atualizada.');
  });
  $('#btn-bcd-timeout')?.addEventListener('click', async () => {
    const r = await invoke('bcd:set-timeout', { seconds: Number($('#bcd-timeout')?.value || 10) });
    if (r?.bcd) renderBcd(r.bcd);
    showToast(r?.message || 'Tempo salvo!');
  });
  $('#btn-bcd-graphical')?.addEventListener('click', async () => {
    const r = await invoke('bcd:set-policy', { graphical: true });
    if (r?.bcd) renderBcd(r.bcd);
    showToast(r?.message || 'Atualizado!');
  });
  $('#btn-bcd-legacy')?.addEventListener('click', async () => {
    const r = await invoke('bcd:set-policy', { graphical: false });
    if (r?.bcd) renderBcd(r.bcd);
    showToast(r?.message || 'Atualizado!');
  });
  $('#btn-bcd-backup')?.addEventListener('click', async () => {
    const r = await invoke('bcd:backup');
    if (r?.bcd) renderBcd(r.bcd);
    showToast(r?.message || 'Backup criado!');
  });

  $('#btn-vhdx-logs')?.addEventListener('click', async () => {
    const vhdx = state.probe?.existingVhdxFiles?.[0];
    if (!vhdx) { showToast('Nenhum LumeStationOS.vhdx encontrado nos discos.'); return; }
    showToast('Montando VHDX em modo leitura para ler os logs Panther...');
    const r = await invoke('vhdx:inspect-logs', { vhdxPath: vhdx });
    $('#build-log').textContent = r?.logText || 'Sem logs encontrados.';
    showToast(r?.ok ? 'Logs carregados no console abaixo!' : 'Erro ao ler logs do VHDX.');
  });

  $('#btn-vhdx-audit')?.addEventListener('click', async () => {
    const vhdx = state.probe?.existingVhdxFiles?.[0];
    if (!vhdx) { showToast('Nenhum LumeStationOS.vhdx encontrado nos discos.'); return; }
    $('#build-log').textContent = '🔬 Executando Auditoria Completa de 7 pontos no VHDX...';
    const r = await invoke('vhdx:audit', { vhdxPath: vhdx });
    $('#build-log').textContent = r?.reportText || 'Erro ao auditar VHDX.';
    showToast(r?.ok
      ? (r.issues === 0 ? '✅ Auditoria: Tudo 100% saudável!' : `⚠️ Auditoria encontrou ${r.issues} pendência(s) — veja o console abaixo!`)
      : 'Erro ao auditar VHDX.');
  });

  $('#btn-vhdx-inject-gpu')?.addEventListener('click', async () => {
    const vhdx = state.probe?.existingVhdxFiles?.[0];
    if (!vhdx) { showToast('Nenhum LumeStationOS.vhdx encontrado nos discos.'); return; }
    if (!confirm(`Executar Auto-Reparo Gaming em:\n${vhdx}?\n\n1) Injeta SOMENTE o driver da sua GPU física (NVIDIA/AMD/Intel — zero rede/NDIS/VPN!)\n2) Sincroniza DLLs oficiais ausentes de Visual C++ 2015–2022, DirectX Legacy e Vulkan\n3) Corrige o Pagefile para gerenciamento automático (remove o popup!)\n4) Re-executa a auditoria de saúde no final!`))
      return;
    $('#build-log').textContent = '';
    const r = await invoke('vhdx:inject-gpu', { vhdxPath: vhdx });
    showToast(r?.message || 'Concluído!');
    if (r?.ok) {
      const aud = await invoke('vhdx:audit', { vhdxPath: vhdx });
      if (aud?.reportText) appendLog('\n' + aud.reportText);
    }
  });

  $('#btn-vhdx-migrate-data')?.addEventListener('click', async () => {
    const vhdx = state.probe?.existingVhdxFiles?.[0];
    if (!vhdx) { showToast('Nenhum LumeStationOS.vhdx encontrado nos discos.'); return; }
    const lumeDir = ($('#vhdx-lume-dir')?.value || state.probe?.detectedLumeStationDir || '').replace(/[\\\/]+$/, '');
    const defaultData = lumeDir ? `${lumeDir}\\Data` : '';
    if (!confirm(`Migrar suas configurações, biblioteca de jogos/Recomps/emuladores, capas, saves e ferramentas (PresentMon/OBS/FFmpeg) do seu PC atual para dentro do LumeStation OS?\n\nOrigem: ${defaultData || 'Detectada automaticamente'}\nDestino: ${vhdx} (C:\\LumeStation\\Data com portable.flag)\n\nObservação: só fica no seu VHDX local e pula caches pesados do navegador.`))
      return;
    $('#build-log').textContent = '';
    const r = await invoke('vhdx:migrate-data', { vhdxPath: vhdx, sourceDataDir: defaultData });
    showToast(r?.message || 'Migração finalizada!');
  });

  $('#btn-vhdx-update-lume')?.addEventListener('click', async () => {
    const vhdx = state.probe?.existingVhdxFiles?.[0];
    if (!vhdx) { showToast('Nenhum LumeStationOS.vhdx encontrado nos discos.'); return; }
    const r = await invoke('vhdx:update-lume', {
      vhdxPath: vhdx,
      sourceDir: $('#vhdx-lume-dir')?.value || '',
      downloadLatest: !!$('#chk-dl-lume')?.checked
    });
    showToast(r?.message || 'Atualização concluída!');
  });

  $('#btn-vhdx-uninstall')?.addEventListener('click', async () => {
    const lumeEntry = (state.bcd?.entries || []).find((e) => e.isLumeStationOs && !e.isCurrent);
    const vhdx = state.probe?.existingVhdxFiles?.[0] || '';
    if (!lumeEntry && !vhdx) {
      showToast('Nenhuma instalação do LumeStation OS encontrada para remover.');
      return;
    }
    const delFile = vhdx ? confirm(`Remover a entrada de Dual Boot do LumeStation OS?\n\nClique OK para TAMBÉM apagar o arquivo ${vhdx} e liberar espaço no SSD.`) : false;
    if (!vhdx && !confirm('Remover a entrada do LumeStation OS do menu de boot?')) return;

    const r = await invoke('vhdx:uninstall', { bcdId: lumeEntry?.identifier || '', vhdxPath: vhdx, deleteVhdx: delFile });
    if (r?.probe) renderSystemProbe(r.probe);
    if (r?.bcd) renderBcd(r.bcd);
    showToast(r?.message || 'LumeStation OS removido!');
  });

  // Boot init
  invoke('app:init').then((r) => {
    if (r?.version && $('#app-ver')) $('#app-ver').textContent = `v${r.version}`;
    if (r?.probe) renderSystemProbe(r.probe);
    if (r?.bcd) renderBcd(r.bcd);
  });
})();
