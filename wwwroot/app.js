const STATUSES = ["New", "Investigating", "Waiting", "Resolved"];

let issues = [];
let currentView = "board";
let activeIssueId = null;
let pendingFiles = [];
let allDevices = [];
let devicesByHost = new Map();
let topMapPublicUrl = "";
let radarData = null;
let activeRadarTab = "highDisk";

const $ = (id) => document.getElementById(id);

async function init() {
  bindEvents();
  await Promise.all([loadStatus(), loadDevices(), loadIssues()]);
  connectLiveUpdates();
  setInterval(loadStatus, 30000);
  setInterval(loadDevices, 60000);
}

function connectLiveUpdates() {
  try {
    const es = new EventSource("/api/events");
    es.onmessage = (e) => {
      if (e.data === "refresh") {
        loadIssues();
      }
    };
    es.onerror = () => {
      es.close();
      setTimeout(connectLiveUpdates, 5000);
    };
  } catch {
    setInterval(loadIssues, 10000);
  }
}

function bindEvents() {
  $("btnBoardView").onclick = () => switchView("board");
  $("btnListView").onclick = () => switchView("list");
  $("btnRefresh").onclick = async () => {
    await fetch("/api/sync", { method: "POST" }).catch(() => {});
    loadStatus();
    loadDevices();
    loadIssues();
  };
  $("btnRadar").onclick = openRadar;
  $("closeRadar").onclick = closeRadar;
  $("radarBackdrop").onclick = (e) => { if (e.target === $("radarBackdrop")) closeRadar(); };
  $("btnRadarSync").onclick = async () => {
    await fetch("/api/sync", { method: "POST" }).catch(() => {});
    setTimeout(async () => {
      await Promise.all([loadStatus(), loadDevices(), loadRadar()]);
    }, 600);
  };
  $("radarSearch").oninput = renderRadar;
  document.querySelectorAll(".radar-tab").forEach((btn) => {
    btn.onclick = () => {
      activeRadarTab = btn.dataset.tab;
      document.querySelectorAll(".radar-tab").forEach(b => b.classList.toggle("active", b === btn));
      renderRadar();
    };
  });

  $("quickDumpForm").onsubmit = handleQuickDump;
  $("detailHostname").oninput = (e) => renderDeviceCard(e.target.value);
  $("btnNewIssue").onclick = openNewModal;
  $("closeNewModal").onclick = closeNewModal;
  $("cancelNewModal").onclick = closeNewModal;

  $("searchInput").oninput = debounce(loadIssues, 200);
  $("filterCategory").onchange = loadIssues;
  $("filterPriority").onchange = loadIssues;
  const hideToggle = $("hideOldResolved");
  hideToggle.checked = localStorage.getItem("hideOldResolved") !== "false";
  hideToggle.onchange = () => {
    localStorage.setItem("hideOldResolved", String(hideToggle.checked));
    renderBoard();
  };

  $("newIssueForm").onsubmit = handleCreateIssue;
  $("newFiles").onchange = (e) => addPendingFiles(e.target.files);

  const dz = $("dropZone");
  dz.ondragover = (e) => { e.preventDefault(); dz.classList.add("drag-over"); };
  dz.ondragleave = () => dz.classList.remove("drag-over");
  dz.ondrop = (e) => {
    e.preventDefault();
    dz.classList.remove("drag-over");
    addPendingFiles(e.dataTransfer.files);
  };

  // Clipboard screenshot paste when New Issue modal is open
  document.addEventListener("paste", (e) => {
    if ($("newModal").classList.contains("hidden")) return;
    const files = [];
    for (const item of e.clipboardData?.items || []) {
      if (item.kind === "file") {
        const f = item.getAsFile();
        if (f) files.push(f);
      }
    }
    if (files.length > 0) addPendingFiles(files);
  });

  // Keyboard shortcuts
  document.addEventListener("keydown", (e) => {
    if (e.key === "Escape") {
      $("lightbox").classList.add("hidden");
      closeNewModal();
      closeDrawer();
      closeRadar();
    } else if (e.key === "/" && !isTypingInField(e.target)) {
      e.preventDefault();
      $("quickText").focus();
    } else if (e.key.toLowerCase() === "n" && !isTypingInField(e.target) && $("newModal").classList.contains("hidden")) {
      e.preventDefault();
      openNewModal();
    }
  });

  $("closeDrawer").onclick = closeDrawer;
  $("drawerBackdrop").onclick = (e) => { if (e.target === $("drawerBackdrop")) closeDrawer(); };
  $("btnSaveDetail").onclick = saveDetail;
  $("btnDeleteIssue").onclick = deleteActiveIssue;
  $("btnRetriage").onclick = retriageActiveIssue;
  $("addNoteForm").onsubmit = handleAddNote;
  $("detailAddFiles").onchange = handleAddDetailFiles;
  $("lightbox").onclick = () => $("lightbox").classList.add("hidden");
}

function isTypingInField(el) {
  return ["INPUT", "TEXTAREA", "SELECT"].includes(el?.tagName);
}

function debounce(fn, ms) {
  let t;
  return (...args) => { clearTimeout(t); t = setTimeout(() => fn(...args), ms); };
}

async function loadStatus() {
  try {
    const res = await fetch("/api/status");
    const data = await res.json();
    const pills = [];
    const backupTip = data.lastBackupUtc
      ? `Daily backup OK (${new Date(data.lastBackupUtc).toLocaleDateString()})`
      : "Daily backups enabled";
    pills.push(`<span class="pill pill-ok" title="${escapeHtml(backupTip)}">SQLite OK</span>`);

    if (data.ollama?.online) {
      const label = data.ollama.visionReady
        ? `Ollama + Vision`
        : `Ollama: ${escapeHtml(data.ollama.model)}`;
      const tip = data.ollama.visionReady
        ? `Text: ${data.ollama.model} | Vision: ${data.ollama.visionModel}`
        : `Text: ${data.ollama.model}`;
      pills.push(`<span class="pill pill-ok" title="${escapeHtml(tip)}">${label}</span>`);
    } else {
      pills.push(`<span class="pill pill-warn" title="Ollama offline — using built-in regex/keyword rules">Triage: Rules Fallback</span>`);
    }

    if (data.m365?.enabled && data.m365?.configured) {
      const cls = data.m365.lastError ? "pill-warn" : "pill-ok";
      const label = data.m365.lastError ? `M365 Error` : `M365 Poller Active`;
      pills.push(`<span class="pill ${cls}" title="${escapeHtml(data.m365.lastError || 'Polling Shared Mailbox / Teams')}">${label}</span>`);
    } else {
      pills.push(`<span class="pill pill-muted" title="Configure M365 in appsettings.json to enable email/Teams intake">M365 Poller: Standby</span>`);
    }

    const tm = data.topMap;
    topMapPublicUrl = tm?.publicUrl || "";
    const radarBtn = $("btnRadar");
    const radarBadge = $("radarBadge");
    if (tm?.online) {
      const mapTip = `Synced ${tm.deviceCount} devices from TopMap${tm.lastSyncedUtc ? " (" + new Date(tm.lastSyncedUtc).toLocaleTimeString() + ")" : ""}`;
      if (topMapPublicUrl) {
        pills.push(`<a class="pill pill-ok" href="${escapeHtml(topMapPublicUrl)}" target="_blank" rel="noopener" title="${escapeHtml(mapTip)}">Map: ${tm.deviceCount} PCs ↗</a>`);
      } else {
        pills.push(`<span class="pill pill-ok" title="${escapeHtml(mapTip)}">Map: ${tm.deviceCount} PCs</span>`);
      }
      radarBtn.classList.remove("hidden");
      const hdCount = tm.highDiskCount ?? 0;
      radarBadge.textContent = String(hdCount);
      radarBadge.classList.toggle("has-alerts", hdCount > 0);
    } else if (tm?.enabled) {
      pills.push(`<span class="pill pill-muted" title="${escapeHtml(tm.lastError || 'Waiting for TopMap at configured BaseUrl')}">Map: Standby</span>`);
      radarBtn.classList.add("hidden");
    } else {
      radarBtn.classList.add("hidden");
    }

    $("statusPills").innerHTML = pills.join("");
  } catch {
    $("statusPills").innerHTML = `<span class="pill pill-warn">API Unreachable</span>`;
  }
}

async function loadDevices() {
  try {
    const res = await fetch("/api/devices");
    if (!res.ok) return;
    allDevices = await res.json();
    devicesByHost = new Map();
    for (const d of allDevices) {
      if (d.hostname) devicesByHost.set(d.hostname.toUpperCase(), d);
    }

    const dl = $("deviceHostnameList");
    dl.innerHTML = allDevices.map(d => {
      const parts = [d.displayName, d.buildingName || d.locationTag, d.userFullName || d.lastLoggedInUser].filter(Boolean);
      const label = parts.join(" · ");
      return `<option value="${escapeHtml(d.hostname)}"${label ? ` label="${escapeHtml(label)}"` : ""}></option>`;
    }).join("");

    renderBoard();
  } catch {
    // Keep existing cached devices on transient error
  }
}

async function handleQuickDump(e) {
  e.preventDefault();
  const textEl = $("quickText");
  const hostEl = $("quickHostname");
  const btn = $("btnQuickDump");
  const text = textEl.value.trim();
  if (!text) return;

  btn.disabled = true;
  try {
    const res = await fetch("/api/issues/quick", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        text,
        hostname: hostEl.value.trim() || null
      })
    });
    if (!res.ok) {
      const err = await res.json().catch(() => ({}));
      showToast(err.error || "Failed to save issue");
      return;
    }
    const created = await res.json();
    textEl.value = "";
    hostEl.value = "";
    showToast(`Saved #${created.id} — triaging in background`);
    await loadIssues();
  } catch (err) {
    showToast("Error saving issue: " + (err?.message || "network error"));
  } finally {
    btn.disabled = false;
    textEl.focus();
  }
}

async function loadIssues() {
  const params = new URLSearchParams();
  const q = $("searchInput").value.trim();
  const cat = $("filterCategory").value;
  const prio = $("filterPriority").value;
  if (q) params.set("q", q);
  if (cat) params.set("category", cat);
  if (prio) params.set("priority", prio);

  const res = await fetch(`/api/issues?${params.toString()}`);
  issues = await res.json();

  const openCount = issues.filter(i => i.status !== "Resolved").length;
  $("toolbarStats").textContent = `${openCount} open · ${issues.length} total`;

  renderBoard();
  renderList();
}

function switchView(view) {
  currentView = view;
  $("btnBoardView").classList.toggle("active", view === "board");
  $("btnListView").classList.toggle("active", view === "list");
  $("boardView").classList.toggle("hidden", view !== "board");
  $("listView").classList.toggle("hidden", view !== "list");
}

function renderBoard() {
  const board = $("boardView");
  board.innerHTML = "";

  const hideOld = $("hideOldResolved")?.checked;
  const sevenDaysAgo = Date.now() - 7 * 24 * 60 * 60 * 1000;

  for (const status of STATUSES) {
    let colIssues = issues.filter(i => i.status === status);
    if (status === "Resolved" && hideOld) {
      colIssues = colIssues.filter(i => new Date(i.updatedAt).getTime() >= sevenDaysAgo);
    }
    const col = document.createElement("div");
    col.className = "column";
    col.dataset.status = status;

    col.ondragover = (e) => { e.preventDefault(); col.classList.add("drag-over"); };
    col.ondragleave = () => col.classList.remove("drag-over");
    col.ondrop = async (e) => {
      e.preventDefault();
      col.classList.remove("drag-over");
      const id = Number(e.dataTransfer.getData("text/plain"));
      if (!id) return;
      await fetch(`/api/issues/${id}`, {
        method: "PATCH",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ status })
      });
      await loadIssues();
    };

    col.innerHTML = `
      <div class="column-header">
        <span>${status}</span>
        <span class="column-count">${colIssues.length}</span>
      </div>
      <div class="column-cards"></div>
    `;

    const container = col.querySelector(".column-cards");
    for (const issue of colIssues) {
      const card = document.createElement("div");
      card.className = `card prio-${issue.priority}`;
      card.draggable = true;
      card.ondragstart = (e) => {
        card.classList.add("dragging");
        e.dataTransfer.setData("text/plain", String(issue.id));
      };
      card.ondragend = () => card.classList.remove("dragging");
      card.onclick = () => openDrawer(issue.id);

      const firstImg = (issue.attachments || []).find(a => a.contentType?.startsWith("image/"));
      const thumbHtml = firstImg
        ? `<img class="card-thumb" src="/api/uploads/${encodeURIComponent(firstImg.storedFileName)}" alt="" loading="lazy" />`
        : "";

      const dev = issue.hostname ? devicesByHost.get(issue.hostname.toUpperCase()) : null;
      const statusDot = dev ? `<span class="status-dot dot-${escapeHtml(dev.status || "Unknown")}" title="${escapeHtml(dev.status || "Unknown")}"></span>` : "";
      const diskBadge = dev && typeof dev.diskUsagePct === "number" && dev.diskUsagePct >= 90
        ? `<span class="badge badge-disk-warn" title="${escapeHtml(dev.diskSummary || "")}">💾 ${dev.diskUsagePct}%</span>`
        : "";

      card.innerHTML = `
        <div class="card-top">
          <span>#${issue.id} · ${escapeHtml(issue.source)}</span>
          <span>${timeAgo(issue.createdAt)}</span>
        </div>
        <div class="card-title">${escapeHtml(issue.title)}</div>
        <div class="card-badges">
          <span class="badge badge-prio-${issue.priority}">${escapeHtml(issue.priority)}</span>
          <span class="badge">${escapeHtml(issue.category)}</span>
          ${issue.hostname ? `<span class="badge badge-host" title="Click to copy hostname" onclick="copyHostname(event, '${escapeHtml(issue.hostname)}')">${statusDot}${escapeHtml(issue.hostname)}</span>` : ""}
          ${diskBadge}
          ${issue.attachments?.length ? `<span class="badge">📎 ${issue.attachments.length}</span>` : ""}
        </div>
        ${thumbHtml}
      `;
      container.appendChild(card);
    }

    board.appendChild(col);
  }
}

function renderList() {
  const tbody = $("listTableBody");
  tbody.innerHTML = issues.map(i => `
    <tr onclick="openDrawer(${i.id})">
      <td class="mono">#${i.id}</td>
      <td><strong>${escapeHtml(i.title)}</strong></td>
      <td><span class="badge">${escapeHtml(i.status)}</span></td>
      <td><span class="badge badge-prio-${i.priority}">${escapeHtml(i.priority)}</span></td>
      <td>${escapeHtml(i.category)}</td>
      <td class="mono">${escapeHtml(i.hostname || "—")}</td>
      <td>${escapeHtml(i.source)}</td>
      <td>${timeAgo(i.updatedAt)}</td>
    </tr>
  `).join("");
}

function openNewModal() {
  pendingFiles = [];
  $("newIssueForm").reset();
  renderPendingFiles();
  $("newModal").classList.remove("hidden");
  $("newTitle").focus();
}

function closeNewModal() {
  $("newModal").classList.add("hidden");
}

function addPendingFiles(fileList) {
  for (const f of fileList) {
    pendingFiles.push(f);
  }
  renderPendingFiles();
}

function renderPendingFiles() {
  $("filePreviewList").innerHTML = pendingFiles.map((f, idx) =>
    `<span class="file-chip">${escapeHtml(f.name || "pasted-image.png")} <button type="button" class="icon-btn" style="font-size:14px" onclick="removePendingFile(${idx})">&times;</button></span>`
  ).join("");
}

window.removePendingFile = (idx) => {
  pendingFiles.splice(idx, 1);
  renderPendingFiles();
};

async function handleCreateIssue(e) {
  e.preventDefault();
  const btn = $("submitNewIssue");
  btn.disabled = true;
  btn.textContent = "Creating...";

  try {
    const fd = new FormData();
    fd.append("title", $("newTitle").value);
    fd.append("description", $("newDescription").value);
    fd.append("category", $("newCategory").value);
    fd.append("priority", $("newPriority").value);
    fd.append("hostname", $("newHostname").value);
    fd.append("source", "Web");
    for (const f of pendingFiles) {
      fd.append("files", f, f.name || `screenshot-${Date.now()}.png`);
    }

    const res = await fetch("/api/issues", { method: "POST", body: fd });
    if (!res.ok) {
      const err = await res.json().catch(() => ({}));
      alert(err.error || "Failed to create issue");
      return;
    }
    closeNewModal();
    await loadIssues();
  } finally {
    btn.disabled = false;
    btn.textContent = "Create Issue";
  }
}

window.openDrawer = async function openDrawer(id) {
  activeIssueId = id;
  const res = await fetch(`/api/issues/${id}`);
  if (!res.ok) return;
  const issue = await res.json();

  $("detailId").textContent = `#${issue.id}`;
  $("detailSource").textContent = issue.source;
  $("detailTriage").textContent = issue.triageMethod ? `Triaged via ${issue.triageMethod}` : "";
  $("detailTitle").value = issue.title;
  $("detailStatus").value = issue.status;
  $("detailPriority").value = issue.priority;
  $("detailCategory").value = issue.category;
  $("detailHostname").value = issue.hostname || "";
  $("detailExternalLink").value = issue.externalLink || "";
  $("detailDescription").value = issue.description || "";
  $("detailTimestamps").textContent = `Created ${new Date(issue.createdAt).toLocaleString()}` +
    (issue.reportedBy ? ` by ${issue.reportedBy}` : "");

  const linkBtn = $("openExternalLink");
  if (issue.externalLink) {
    linkBtn.href = issue.externalLink;
    linkBtn.classList.remove("hidden");
  } else {
    linkBtn.classList.add("hidden");
  }

  renderDeviceCard(issue.hostname);
  renderAttachments(issue.attachments || []);
  renderNotes(issue.notes || []);
  $("drawerBackdrop").classList.remove("hidden");
};

function renderDeviceCard(hostname) {
  const card = $("detailDeviceCard");
  const key = (hostname || "").trim().toUpperCase();
  const dev = key ? devicesByHost.get(key) : null;
  if (!dev) {
    card.classList.add("hidden");
    card.innerHTML = "";
    return;
  }

  const user = dev.userFullName || dev.lastLoggedInUser || "—";
  const location = dev.buildingName || dev.locationTag || "—";
  const modelOs = [dev.model, [dev.osName, dev.osReleaseId].filter(Boolean).join(" ")].filter(Boolean).join(" · ") || "—";
  const diskText = dev.diskSummary || (typeof dev.diskUsagePct === "number" ? `${dev.diskUsagePct}% used` : "—");
  const diskWarn = typeof dev.diskUsagePct === "number" && dev.diskUsagePct >= 90;

  card.innerHTML = `
    <div class="device-card-header">
      <span class="device-card-title">
        <span class="status-dot dot-${escapeHtml(dev.status || "Unknown")}"></span>
        <span class="mono">${escapeHtml(dev.hostname)}</span>
        <span class="badge">${escapeHtml(dev.status || "Unknown")}</span>
      </span>
      <span class="device-card-actions">
        ${dev.ipAddress ? `<button type="button" class="btn btn-secondary btn-sm" onclick="copyText('${escapeHtml(dev.ipAddress)}', 'IP')">Copy IP</button>` : ""}
        ${topMapPublicUrl ? `<a class="btn btn-secondary btn-sm" href="${escapeHtml(topMapPublicUrl)}" target="_blank" rel="noopener">Open on Map ↗</a>` : ""}
      </span>
    </div>
    <div class="device-grid">
      <div><div class="device-field-label">Building / Location</div><div class="device-field-val" title="${escapeHtml(location)}">${escapeHtml(location)}</div></div>
      <div><div class="device-field-label">User</div><div class="device-field-val" title="${escapeHtml(user)}">${escapeHtml(user)}</div></div>
      <div><div class="device-field-label">IP Address</div><div class="device-field-val mono">${escapeHtml(dev.ipAddress || "—")}</div></div>
      <div><div class="device-field-label">Disk</div><div class="device-field-val${diskWarn ? " text-danger" : ""}" title="${escapeHtml(diskText)}">${escapeHtml(diskText)}</div></div>
      <div style="grid-column: 1 / -1;"><div class="device-field-label">Model / OS</div><div class="device-field-val" title="${escapeHtml(modelOs)}">${escapeHtml(modelOs)}</div></div>
    </div>
  `;
  card.classList.remove("hidden");
}

async function openRadar() {
  $("radarBackdrop").classList.remove("hidden");
  await loadRadar();
}

function closeRadar() {
  $("radarBackdrop").classList.add("hidden");
}

async function loadRadar() {
  const listEl = $("radarList");
  listEl.innerHTML = `<span class="meta-text">Loading radar...</span>`;
  try {
    const res = await fetch("/api/radar");
    if (!res.ok) return;
    radarData = await res.json();
    $("radarTabDiskCount").textContent = String(radarData.highDisk?.length || 0);
    $("radarTabStaleCount").textContent = String(radarData.stale?.length || 0);
    $("radarTabOfflineCount").textContent = String(radarData.offline?.length || 0);
    renderRadar();
  } catch {
    listEl.innerHTML = `<span class="meta-text">Could not load radar data.</span>`;
  }
}

function renderRadar() {
  const listEl = $("radarList");
  if (!radarData) return;

  const items = radarData[activeRadarTab] || [];
  const q = $("radarSearch").value.trim().toLowerCase();
  const filtered = q
    ? items.filter(item => {
        const d = item.device || {};
        return [item.hostname, d.displayName, d.userFullName, d.lastLoggedInUser, d.buildingName, d.locationTag, item.reason]
          .some(v => String(v || "").toLowerCase().includes(q));
      })
    : items;

  if (!filtered.length) {
    listEl.innerHTML = `<span class="meta-text">No matching devices in this category.</span>`;
    return;
  }

  listEl.innerHTML = filtered.map(item => {
    const d = item.device || {};
    const metaParts = [
      item.reason,
      d.buildingName || d.locationTag,
      d.userFullName || d.lastLoggedInUser,
      d.ipAddress
    ].filter(Boolean);

    const actionHtml = item.alreadyTracked
      ? `<span class="badge badge-tracked">Tracked ✓</span>`
      : `<button type="button" class="btn btn-primary btn-sm" onclick="trackRadarItem('${escapeHtml(item.hostname)}', '${escapeHtml(activeRadarTab)}')">+ Track</button>`;

    return `
      <div class="radar-item">
        <div class="radar-item-info">
          <div class="radar-item-title">
            <span class="status-dot dot-${escapeHtml(d.status || "Unknown")}"></span>
            <span class="mono">${escapeHtml(item.hostname)}</span>
            <span class="badge badge-prio-${escapeHtml(item.severity)}">${escapeHtml(item.severity)}</span>
          </div>
          <div class="radar-item-meta" title="${escapeHtml(metaParts.join(" · "))}">${escapeHtml(metaParts.join(" · "))}</div>
        </div>
        ${actionHtml}
      </div>
    `;
  }).join("");
}

window.trackRadarItem = async (hostname, tab) => {
  if (!radarData) return;
  const item = (radarData[tab] || []).find(i => i.hostname === hostname);
  if (!item) return;

  const d = item.device || {};
  const title = tab === "highDisk"
    ? `${item.hostname}: ${item.reason}`
    : tab === "stale"
      ? `${item.hostname}: Stale / not seen in >30 days`
      : `${item.hostname}: Device offline`;

  const descLines = [
    `Tracked from Ninja Radar (via TopMap).`,
    `Status: ${d.status || "Unknown"}`,
    d.buildingName || d.locationTag ? `Location: ${d.buildingName || d.locationTag}` : "",
    d.userFullName || d.lastLoggedInUser ? `Last User: ${d.userFullName || d.lastLoggedInUser}` : "",
    d.ipAddress ? `IP: ${d.ipAddress}` : "",
    d.diskSummary ? `Disk: ${d.diskSummary}` : "",
    d.lastContact ? `Last Contact: ${d.lastContact}` : ""
  ].filter(Boolean);

  const category = tab === "highDisk" ? "Hardware" : (tab === "offline" ? "Network" : "Hardware");

  const res = await fetch("/api/issues?autoTriage=false", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      title,
      description: descLines.join("\n"),
      status: "New",
      priority: item.severity,
      category,
      hostname: item.hostname,
      source: "Radar",
      externalLink: topMapPublicUrl || ""
    })
  });

  if (!res.ok) {
    showToast("Failed to add device to board");
    return;
  }

  const created = await res.json();
  showToast(`Added #${created.id} to board`);
  await Promise.all([loadIssues(), loadStatus(), loadRadar()]);
};

window.copyText = async (val, label) => {
  try {
    await navigator.clipboard.writeText(val);
    showToast(`Copied ${label}: ${val}`);
  } catch {
    showToast(val);
  }
};

function closeDrawer() {
  $("drawerBackdrop").classList.add("hidden");
  activeIssueId = null;
}

function renderAttachments(atts) {
  const container = $("detailAttachments");
  if (!atts.length) {
    container.innerHTML = `<span class="meta-text">No attachments yet.</span>`;
    return;
  }
  container.innerHTML = atts.map(a => {
    const url = `/api/uploads/${encodeURIComponent(a.storedFileName)}`;
    if (a.contentType?.startsWith("image/")) {
      return `
        <div class="att-card">
          <img src="${url}" alt="${escapeHtml(a.fileName)}" onclick="openLightbox('${url}')" />
          <span class="att-name" title="${escapeHtml(a.fileName)}">${escapeHtml(a.fileName)}</span>
        </div>
      `;
    }
    return `
      <a class="att-card" href="${url}" target="_blank" rel="noopener">
        <div style="height:95px;display:grid;place-items:center;font-size:26px;">📄</div>
        <span class="att-name" title="${escapeHtml(a.fileName)}">${escapeHtml(a.fileName)}</span>
      </a>
    `;
  }).join("");
}

window.openLightbox = (url) => {
  $("lightboxImg").src = url;
  $("lightbox").classList.remove("hidden");
};

function renderNotes(notes) {
  const container = $("detailNotes");
  if (!notes.length) {
    container.innerHTML = `<span class="meta-text">No notes yet.</span>`;
    return;
  }
  container.innerHTML = notes.map(n => `
    <div class="note-item">
      <div class="note-meta">${escapeHtml(n.author)} · ${new Date(n.createdAt).toLocaleString()}</div>
      <div>${escapeHtml(n.content)}</div>
    </div>
  `).join("");
}

async function saveDetail() {
  if (!activeIssueId) return;
  const payload = {
    title: $("detailTitle").value.trim(),
    status: $("detailStatus").value,
    priority: $("detailPriority").value,
    category: $("detailCategory").value,
    hostname: $("detailHostname").value.trim().toUpperCase(),
    externalLink: $("detailExternalLink").value.trim(),
    description: $("detailDescription").value
  };
  await fetch(`/api/issues/${activeIssueId}`, {
    method: "PATCH",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(payload)
  });
  await loadIssues();
  await openDrawer(activeIssueId);
}

async function deleteActiveIssue() {
  if (!activeIssueId) return;
  if (!confirm(`Delete issue #${activeIssueId}?`)) return;
  await fetch(`/api/issues/${activeIssueId}`, { method: "DELETE" });
  closeDrawer();
  await loadIssues();
}

async function retriageActiveIssue() {
  if (!activeIssueId) return;
  const btn = $("btnRetriage");
  btn.disabled = true;
  btn.textContent = "Triaging...";
  try {
    const res = await fetch(`/api/issues/${activeIssueId}/triage`, { method: "POST" });
    const updated = res.ok ? await res.json() : null;
    await loadIssues();
    await openDrawer(activeIssueId);
    if (updated?.triageMethod) {
      showToast(`Triaged via ${updated.triageMethod}`);
    }
  } finally {
    btn.disabled = false;
    btn.textContent = "Smart Triage";
  }
}

async function handleAddNote(e) {
  e.preventDefault();
  if (!activeIssueId) return;
  const content = $("noteInput").value.trim();
  if (!content) return;
  await fetch(`/api/issues/${activeIssueId}/notes`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ content })
  });
  $("noteInput").value = "";
  await openDrawer(activeIssueId);
}

async function handleAddDetailFiles(e) {
  if (!activeIssueId || !e.target.files?.length) return;
  const fd = new FormData();
  for (const f of e.target.files) fd.append("files", f);
  await fetch(`/api/issues/${activeIssueId}/attachments`, { method: "POST", body: fd });
  e.target.value = "";
  await loadIssues();
  await openDrawer(activeIssueId);
}

function timeAgo(iso) {
  const sec = Math.max(0, Math.floor((Date.now() - new Date(iso).getTime()) / 1000));
  if (sec < 60) return "just now";
  const min = Math.floor(sec / 60);
  if (min < 60) return `${min}m ago`;
  const hr = Math.floor(min / 60);
  if (hr < 24) return `${hr}h ago`;
  return `${Math.floor(hr / 24)}d ago`;
}

function escapeHtml(s) {
  return String(s ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

window.copyHostname = async (e, hostname) => {
  e.stopPropagation();
  try {
    await navigator.clipboard.writeText(hostname);
    showToast(`Copied hostname: ${hostname}`);
  } catch {
    showToast(hostname);
  }
};

function showToast(msg) {
  const el = document.createElement("div");
  el.className = "toast";
  el.textContent = msg;
  document.body.appendChild(el);
  setTimeout(() => el.remove(), 2200);
}

init();
