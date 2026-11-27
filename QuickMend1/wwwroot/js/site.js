// --- GLOBAL DATA STORAGE ---
// Patient records (case investigation / pedia / child health forms) still
// live in localStorage for now - only the queue itself has moved to MySQL.
// A follow-up pass can migrate those the same way if you want everything
// server-side.
let patientFormDataByDate = JSON.parse(localStorage.getItem('quickmend_data_by_date')) || {};

// MYSQL INTEGRATION: ticket numbers, WAITING/SERVED status, and the
// total/pending counts are now owned entirely by the database (see
// QueueApiController + daily_counters table) instead of being tracked in
// the browser. This is what makes two different PCs see the same queue.
const QUEUE_API = "/api/queue";

// Patient records are identified by their numeric id (the hospital case
// number is typed in by staff and can be empty at first).
let currentProfileId = null;  // record shown on the Patient Records Profile
let linkedRecordId = null;    // record a form was opened for (from the profile)
let examPrefilledName = '';   // name shown when the exam form was opened from a profile
let latestAppointmentRequest = null;

// MYSQL INTEGRATION: catches an expired/missing login session on ANY
// fetch() call in the app (queue, records, or auth endpoints) without
// needing to add error-handling to every individual call site. If a
// staff-only endpoint returns 401 while the dashboard is open, this bumps
// the user back to the login screen instead of silently failing.
const _nativeFetch = window.fetch.bind(window);
window.fetch = async function (...args) {
    const res = await _nativeFetch(...args);
    const dashboardEl = document.getElementById('dashboardState');
    const dashboardVisible = dashboardEl && dashboardEl.style.display !== 'none';
    if (res.status === 401 && dashboardVisible) {
        currentUser = null;
        alert("Your session has expired. Please log in again.");
        showWelcome();
    }
    return res;
};
let totalPatients = 0;
let pendingQueue = 0;

// FIX: patient-entered text (names, addresses, etc.) was being inserted
// straight into innerHTML / onclick attributes. A name containing a
// quote or "<" could break the row's buttons or inject markup.
// escapeHtml() is for text shown on the page; escapeAttr() is for values
// placed inside a single-quoted onclick="..." attribute.
function escapeHtml(str) {
    return String(str === undefined || str === null ? '' : str).replace(/[&<>"']/g, function (c) {
        return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
}
function escapeAttr(str) {
    return String(str === undefined || str === null ? '' : str).replace(/\\/g, '\\\\').replace(/'/g, "\\'");
}

// yyyy-mm-dd in the computer's own (local) time.
function toDateString(d) {
    const pad = n => String(n).padStart(2, '0');
    return d.getFullYear() + '-' + pad(d.getMonth() + 1) + '-' + pad(d.getDate());
}

// FIX: this used toISOString(), which is the UTC date. In the Philippines
// (UTC+8) that is still "yesterday" from midnight until 8 AM, so early
// morning registrations/records were filed and shown under the wrong day.
function getTodayString() {
    return toDateString(new Date());
}

let currentViewingDate = getTodayString();

function persistData() {
    localStorage.setItem('quickmend_data_by_date', JSON.stringify(patientFormDataByDate));
}

// --- FULL DATA RESET ON RUN ---
function resetAllData() {
    // FIX: localStorage.clear() wiped every key for the whole site, not
    // just QuickMend's own data. Now it only removes QuickMend's keys.
    // MYSQL INTEGRATION: the queue AND all patient records (Case
    // Investigation / Pedia / Child Health / Medical Exam) now live in
    // MySQL, so this only clears leftover local caches - it does NOT
    // delete anything from the database. Truncate queue_tickets,
    // daily_counters, and patient_records directly in MySQL if you need
    // a full wipe.
    ['quickmend_data_by_date', 'quickmend_upcoming_list',
        'quickmend_serving_now', 'quickmend_trigger',
        'quickmend_list_trigger'].forEach(k => localStorage.removeItem(k));
    patientFormDataByDate = {};
    totalPatients = 0;
    pendingQueue = 0;

    const monitorServing = document.getElementById('monitorServingNumber');
    if (monitorServing) monitorServing.innerText = "--";

    updateDashboardStats();
    updateQueueUI();
    updateTableUI();
}

// --- THERMAL PRINTER LOGIC ---
function printQueueTicket(queueNumber, type, appointment = null) {
    let iframe = document.getElementById('printFrame');
    if (!iframe) {
        iframe = document.createElement('iframe');
        iframe.id = 'printFrame';
        iframe.style.position = 'fixed';
        iframe.style.width = '0';
        iframe.style.height = '0';
        iframe.style.border = 'none';
        document.body.appendChild(iframe);
    }

    // NOTE: "long blank feed after the ticket" on a thermal printer is
    // almost always the Windows printer driver's paper size being set to
    // Letter/A4 instead of a roll/continuous size - fix that in the
    // printer's Properties first. The tweaks below (explicit zero
    // heights/margins on html too, not just body, and removing the
    // iframe after printing) are a defensive backstop, not a full fix on
    // their own if the driver itself is set to a fixed long page.
    const receiptHtml = `
        <html>
            <head>
                <style>
                    @page { margin: 0; size: 80mm auto; }
                    html, body {
                        margin: 0; padding: 0; height: auto;
                    }
                    body { 
                        padding: 5px; width: 72mm; 
                        font-family: 'Courier New', monospace; text-align: center;
                    }
                    .header { font-size: 1.1rem; font-weight: bold; }
                    .type { font-size: 0.8rem; text-transform: uppercase; margin-bottom: 5px; }
                    .divider { border-top: 1px dashed #000; margin: 5px 0; }
                    .number { font-size: 3rem; font-weight: 900; line-height: 1; margin: 5px 0; }
                    .appointment { font-size: 0.9rem; line-height: 1.4; }
                    .footer { font-size: 0.7rem; line-height: 1.1; margin-bottom: 0; }
                </style>
            </head>
            <body>
                <div class="header">QUICKMEND</div>
                <div class="type">${type}</div>
                <div class="divider"></div>
                <div class="number">${escapeHtml(queueNumber)}</div>
                <div class="divider"></div>
                ${appointment
                    ? `<div class="appointment">Preferred visit:<br>${escapeHtml(appointment.date)}<br>${escapeHtml(appointment.time)}</div><div class="divider"></div>`
                    : ''}
                <div class="footer">
                    ${appointment
                    ? 'Request only; not a confirmed appointment. Contact the clinic to confirm.<br>'
                    : 'Please wait for your number.<br>'}
                    ${new Date().toLocaleDateString()} ${new Date().toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}
                </div>
            </body>
        </html>
    `;

    const doc = iframe.contentWindow.document;
    doc.open();
    doc.write(receiptHtml);
    doc.close();

    setTimeout(() => {
        iframe.contentWindow.focus();
        iframe.contentWindow.print();
        // Drop the iframe once printing has handed off to the OS dialog/
        // spooler, so a leftover frame can't affect the next ticket.
        setTimeout(() => { iframe.remove(); }, 1000);
    }, 300);
}

// --- Global View Controllers ---
function hideAll() {
    const screens = ['welcomeState', 'choiceState', 'walkInFormState', 'onlineFormState', 'adminLoginState'];
    screens.forEach(id => {
        const el = document.getElementById(id);
        if (el) el.style.display = 'none';
    });
    document.getElementById('portalWrapper').style.display = 'none';
    document.getElementById('dashboardState').style.display = 'none';
}

function showWelcome() { hideAll(); document.getElementById('portalWrapper').style.display = 'flex'; document.getElementById('welcomeState').style.display = 'block'; }
function showChoices() { hideAll(); document.getElementById('portalWrapper').style.display = 'flex'; document.getElementById('choiceState').style.display = 'block'; }
function showWalkInForm() {
    hideAll();
    document.getElementById('portalWrapper').style.display = 'flex';
    document.getElementById('walkInFormState').style.display = 'block';
    document.getElementById('walkInLastName').focus({ preventScroll: true });
}
function showOnlineForm() {
    hideAll();
    document.getElementById('portalWrapper').style.display = 'flex';
    document.getElementById('onlineFormState').style.display = 'block';
    document.getElementById('onlineLastName').focus({ preventScroll: true });
}
function showAdminLogin() { hideAll(); document.getElementById('portalWrapper').style.display = 'flex'; document.getElementById('adminLoginState').style.display = 'block'; }

// MYSQL INTEGRATION: replaces the old hardcoded admin/admin123 check.
// currentUser is set after a real server-verified login (see the
// adminLoginForm handler and checkExistingSession below).
let currentUser = null; // { username, role, fullName }

// Which sidebar nav items each role is allowed to see. Admin sees
// everything; nav-overview and nav-display aren't listed because every
// logged-in role can see those.
const ROLE_NAV = {
    Receptionist: ['nav-queue'],
    Nurse: ['nav-forms', 'nav-records', 'nav-summary'],
    Doctor: ['nav-forms', 'nav-records', 'nav-summary'],
    Admin: ['nav-queue', 'nav-forms', 'nav-records', 'nav-summary', 'nav-manageusers']
};
const ALL_GATED_NAV = ['nav-queue', 'nav-forms', 'nav-records', 'nav-summary', 'nav-manageusers'];

function applyRoleVisibility(role) {
    const allowed = ROLE_NAV[role] || [];
    ALL_GATED_NAV.forEach(id => {
        const el = document.getElementById(id);
        if (el) el.style.display = allowed.includes(id) ? '' : 'none';
    });
}

function showDashboard() {
    hideAll();
    document.getElementById('dashboardState').style.display = 'flex';
    if (currentUser) {
        applyRoleVisibility(currentUser.role);
        const roleEl = document.getElementById('sidebarUserRole');
        const nameEl = document.getElementById('sidebarUserName');
        if (roleEl) roleEl.innerText = currentUser.role;
        if (nameEl) nameEl.innerText = currentUser.fullName || currentUser.username;
    }
    // Land on whichever tab this role actually has access to, instead of
    // always defaulting to a tab (like Queue List) a Nurse/Doctor account
    // can't see.
    const landingTab = (currentUser && currentUser.role === 'Receptionist') ? 'queue' : 'overview';
    switchTab(landingTab);
}

async function logout() {
    try { await fetch('/api/auth/logout', { method: 'POST' }); } catch (err) { console.error(err); }
    currentUser = null;
    showWelcome();
}

// Checks for an existing login cookie on page load, so a refresh doesn't
// force staff to log in again every time.
async function checkExistingSession() {
    try {
        const res = await fetch('/api/auth/me');
        if (res.status === 204) return;
        if (!res.ok) return;
        currentUser = await res.json();
        showDashboard();
    } catch (err) {
        console.error(err);
    }
}

// --- Manage Users (Admin only) ---
let staffUsersCache = [];

async function loadUsersList() {
    const tbody = document.getElementById('usersTableBody');
    if (!tbody) return;
    try {
        const res = await fetch('/api/auth/users');
        if (!res.ok) throw new Error("Failed to load users");
        const users = await res.json();
        staffUsersCache = users;
        if (users.length === 0) {
            tbody.innerHTML = `<tr><td colspan="5" style="text-align:center; padding:20px; color:#94a3b8; font-style:italic;">No accounts yet.</td></tr>`;
            return;
        }
        tbody.innerHTML = users.map(u => `
            <tr>
                <td>${escapeHtml(u.username)}</td>
                <td>${escapeHtml(u.fullName || '')}</td>
                <td>${escapeHtml(u.role)}</td>
                <td>${u.isActive ? '<span style="color:#2e7d32; font-weight:bold;">Active</span>' : '<span style="color:#c0392b;">Deactivated</span>'}</td>
                <td>
                    <button type="button" class="user-action-btn reset" onclick="resetUserPassword(${u.id})">Reset Password</button>
                    ${u.isActive
                ? `<button type="button" class="user-action-btn toggle" onclick="deactivateUser(${u.id})">Deactivate</button>`
                : `<button type="button" class="user-action-btn activate" onclick="activateUser(${u.id})">Activate</button>`}
                    <button type="button" class="user-action-btn remove" onclick="removeUser(${u.id})">Remove</button>
                </td>
            </tr>`).join('');
    } catch (err) {
        console.error(err);
        tbody.innerHTML = `<tr><td colspan="5" style="text-align:center; padding:20px; color:#c0392b;">Could not reach the server.</td></tr>`;
    }
}

// Sends one account action and shows the server's message if it is refused
// (for example "You can't remove the account you are logged in with.").
async function callUserApi(url, method, body) {
    try {
        const res = await fetch(url, {
            method,
            headers: body ? { 'Content-Type': 'application/json' } : undefined,
            body: body ? JSON.stringify(body) : undefined
        });
        if (!res.ok) {
            const data = await res.json().catch(() => ({}));
            alert(data.error || "That did not work. Please try again.");
            return false;
        }
        return true;
    } catch (err) {
        console.error(err);
        alert("Could not reach the server. Please try again.");
        return false;
    }
}

function findStaffUser(id) { return staffUsersCache.find(u => u.id === id); }

async function resetUserPassword(id) {
    const user = findStaffUser(id);
    if (!user) return;
    const pw = prompt('Type a new password for "' + user.username + '" (at least 6 characters):');
    if (pw === null) return; // cancelled
    if (pw.length < 6) { alert("The password must be at least 6 characters."); return; }
    if (await callUserApi(`/api/auth/users/${id}/reset-password`, 'POST', { newPassword: pw })) {
        alert('The password for "' + user.username + '" was changed. Give them the new password.');
    }
}

async function deactivateUser(id) {
    const user = findStaffUser(id);
    if (!user || !confirm('Deactivate "' + user.username + '"? They will not be able to log in until you activate the account again.')) return;
    if (await callUserApi(`/api/auth/users/${id}/deactivate`, 'POST')) await loadUsersList();
}

async function activateUser(id) {
    if (await callUserApi(`/api/auth/users/${id}/activate`, 'POST')) await loadUsersList();
}

async function removeUser(id) {
    const user = findStaffUser(id);
    if (!user || !confirm('Remove the account "' + user.username + '" permanently? This cannot be undone.')) return;
    if (await callUserApi(`/api/auth/users/${id}`, 'DELETE')) await loadUsersList();
}

document.addEventListener("DOMContentLoaded", function () {
    const createUserForm = document.getElementById('createUserForm');
    if (createUserForm) {
        createUserForm.addEventListener('submit', async function (e) {
            e.preventDefault();
            const username = document.getElementById('newUserUsername').value;
            const fullName = document.getElementById('newUserFullName').value;
            const password = document.getElementById('newUserPassword').value;
            const role = document.getElementById('newUserRole').value;
            try {
                const res = await fetch('/api/auth/users', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ username, fullName, password, role })
                });
                const data = await res.json();
                if (!res.ok) { alert(data.error || "Could not create account."); return; }
                createUserForm.reset();
                await loadUsersList();
            } catch (err) {
                console.error(err);
                alert("Could not reach the server - the account was not created. Please try again.");
            }
        });
    }
});

function toggleSubmenu() {
    const submenu = document.getElementById('submenu-patient');
    submenu.style.display = submenu.style.display === 'none' ? 'block' : 'none';
}

function switchTab(tabId) {
    linkedRecordId = null; // set again by switchTabFromProfile when opening a form from a profile
    if (tabId === 'checkup') { // never show the previous patient's data
        const examForm = document.getElementById('checkupForm');
        if (examForm) examForm.reset();
        examPrefilledName = '';
    }
    const sections = ['overview', 'forms', 'pedia', 'childhealth', 'checkup', 'records', 'single-record', 'queue', 'displaySection', 'summary', 'manageusers'];
    const sidebar = document.getElementById('sidebar') || document.querySelector('.sidebar');

    sections.forEach(s => {
        const el = document.getElementById('tab-' + s) || document.getElementById(s + '-section') || document.getElementById(s);
        if (el) el.style.display = 'none';
    });

    document.querySelectorAll('.menu-item').forEach(m => m.classList.remove('active'));
    const title = document.getElementById('dashHeaderTitle');

    if (tabId === 'displaySection') {
        const displayTab = document.getElementById('displaySection');
        if (displayTab) {
            displayTab.style.display = 'block';
            title.innerText = "Live Queue Monitor";
            if (sidebar) sidebar.style.display = 'none';
            const navDisplay = document.getElementById('nav-display');
            if (navDisplay) navDisplay.classList.add('active');

            if (document.documentElement.requestFullscreen) {
                document.documentElement.requestFullscreen();
            } else if (document.documentElement.webkitRequestFullscreen) {
                document.documentElement.webkitRequestFullscreen();
            } else if (document.documentElement.msRequestFullscreen) {
                document.documentElement.msRequestFullscreen();
            }
        }
    } else {
        if (sidebar) sidebar.style.display = 'block';
        if (document.fullscreenElement) {
            if (document.exitFullscreen) document.exitFullscreen();
        }

        if (tabId === 'queue') {
            const queueTab = document.getElementById('tab-queue');
            if (queueTab) {
                queueTab.style.display = 'block';
                title.innerText = "Live Patient Queue";
                const navQueue = document.getElementById('nav-queue');
                if (navQueue) navQueue.classList.add('active');
                updateQueueUI();
            }
        } else if (tabId === 'overview') {
            document.getElementById('tab-overview').style.display = 'block';
            title.innerText = "Staff Dashboard Overview";
            document.getElementById('nav-overview').classList.add('active');
        } else if (tabId === 'forms') {
            document.getElementById('tab-forms').style.display = 'block';
            title.innerText = "Case Investigation Form";
            document.getElementById('nav-case').classList.add('active');
        } else if (tabId === 'pedia') {
            document.getElementById('tab-pedia').style.display = 'block';
            title.innerText = "Clinic Pedia Record";
            document.getElementById('nav-pedia').classList.add('active');
        } else if (tabId === 'childhealth') {
            document.getElementById('tab-childhealth').style.display = 'block';
            title.innerText = "Child Health Record";
            document.getElementById('nav-childhealth').classList.add('active');
        }
        else if (tabId === 'checkup') {
            const checkupSec = document.getElementById('checkup-section');
            if (checkupSec) checkupSec.style.display = 'block';
            title.innerText = "Medical Examination Form";
            const navCheckup = document.getElementById('nav-checkup');
            if (navCheckup) navCheckup.classList.add('active');
        }
        else if (tabId === 'records') {
            document.getElementById('tab-records').style.display = 'block';
            title.innerText = "Patient Records Table";
            document.getElementById('nav-records').classList.add('active');
            updateTableUI();
        } else if (tabId === 'summary') {
            const summaryTab = document.getElementById('tab-summary');
            if (summaryTab) {
                summaryTab.style.display = 'block';
                title.innerText = "Patient Forms Summary";
                updateSummaryTableUI();
            }
        } else if (tabId === 'single-record') {
            document.getElementById('tab-single-record').style.display = 'block';
            document.getElementById('nav-pedia').classList.add('active');
        } else if (tabId === 'manageusers') {
            const usersTab = document.getElementById('tab-manageusers');
            if (usersTab) {
                usersTab.style.display = 'block';
                title.innerText = "Manage Staff Accounts";
                const navUsers = document.getElementById('nav-manageusers');
                if (navUsers) navUsers.classList.add('active');
                loadUsersList();
            }
        }
    }
}

// --- QUEUE LOGIC ---
function syncUpcomingToStorage() {
    const wTickets = Array.from(document.querySelectorAll('#walkInTableBody tr')).map(tr => tr.id.replace('row-', ''));
    const oTickets = Array.from(document.querySelectorAll('#onlineTableBody tr')).map(tr => tr.id.replace('row-', ''));
    const tickets = [...wTickets, ...oTickets].filter(id => id !== "" && !id.includes("No patients"));
    localStorage.setItem('quickmend_upcoming_list', JSON.stringify(tickets));
    localStorage.setItem('quickmend_list_trigger', Date.now());
}

function renderMonitorUpcoming(ticketArray) {
    const monitorUpcoming = document.getElementById('monitorUpcomingBody');
    if (!monitorUpcoming) return;
    if (ticketArray.length === 0) {
        monitorUpcoming.innerHTML = `<tr style="border-bottom: 1px solid #fafafa;"><td style="padding: 15px; font-weight: 600; font-size: 1.1rem; color: #333;">--</td><td style="text-align: right; padding: 15px;"><span class="status-waiting">Waiting</span></td></tr>`;
        return;
    }
    monitorUpcoming.innerHTML = ticketArray.map(num => `
        <tr id="monitor-row-${num}" style="border-bottom: 1px solid #fafafa;">
            <td style="padding: 15px; font-weight: 600; font-size: 1.1rem; color: #333;">${num}</td>
            <td style="text-align: right; padding: 15px;"><span class="status-waiting" style="color: #ef6c00;">Waiting</span></td>
        </tr>
    `).join('');
}

// Row order is decided by the server (QueueApiController.GetQueue):
// walk-ins by priority then arrival, online by the time the patient chose.
const PRIORITY_CATEGORIES = ["Senior Citizen", "PWD", "Pregnant"];

// "08:30:00" or "08:30" -> "8:30 AM"
function formatClock(timeStr) {
    if (!timeStr) return '';
    const parts = String(timeStr).split(':').map(Number);
    if (isNaN(parts[0])) return '';
    return new Date(2000, 0, 1, parts[0], parts[1] || 0).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
}

// "2026-11-20" -> "Nov 20, 2026"
function formatLongDate(dateStr) {
    if (!dateStr) return '';
    const d = new Date(String(dateStr).substring(0, 10) + 'T00:00:00');
    return isNaN(d) ? '' : d.toLocaleDateString([], { month: 'short', day: 'numeric', year: 'numeric' });
}

// What the receptionist sees for an online patient: the time to call them.
function preferredLabel(p) {
    const time = formatClock(p.preferredTime);
    if (!time) return '—';
    const day = p.preferredDate ? String(p.preferredDate).substring(0, 10) : '';
    return (day && day !== currentViewingDate) ? formatLongDate(day) + ' ' + time : time;
}

function renderQueueRows(tbody, list, isOnline) {
    if (list.length === 0) {
        tbody.innerHTML = `<tr><td colspan="7" style="text-align: center; padding: 20px; color: #94a3b8; font-style: italic;">No patients.</td></tr>`;
        return;
    }
    tbody.innerHTML = list.map((p, idx) => `
        <tr id="row-${escapeHtml(p.queueNum)}">
            <td><strong>${escapeHtml(p.queueNum)}</strong></td>
            <td>${escapeHtml(p.patientName)}</td>
            <td>${escapeHtml(p.patientCategory)}${PRIORITY_CATEGORIES.includes(p.patientCategory) ? ' <span title="Priority lane" style="color:#e74c3c;">&#9733;</span>' : ''}</td>
            <td>${escapeHtml(p.ticketType)}</td>
            <td>${isOnline
            ? '<strong>' + escapeHtml(preferredLabel(p)) + '</strong>'
            : escapeHtml(new Date(p.createdAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }))}</td>
            <td><span style="color: #ef6c00; font-weight: bold;">${escapeHtml(p.status)}</span></td>
            <td><button class="btn primary-btn" style="padding: 5px 10px; font-size: 0.8rem; background-color: #1e4d92;" onclick="callPatient('${escapeAttr(p.queueNum)}')">${idx === 0 ? 'CALL NEXT' : 'CALL'}</button></td>
        </tr>`).join('');
}

// MYSQL INTEGRATION: pulls the current queue straight from the database
// instead of localStorage, so every terminal/PC hitting this app sees the
// same list.
async function updateQueueUI() {
    const walkInBody = document.getElementById('walkInTableBody');
    const onlineBody = document.getElementById('onlineTableBody');
    if (!walkInBody || !onlineBody) return;

    try {
        const res = await fetch(`${QUEUE_API}?date=${currentViewingDate}`);
        if (!res.ok) throw new Error("Failed to load queue");
        const data = await res.json();
        renderQueueRows(walkInBody, data.walkIn || []);
        renderQueueRows(onlineBody, data.online || [], true);
        syncUpcomingToStorage(); // keeps the display-board "upcoming" list in sync (same-browser)
    } catch (err) {
        console.error(err);
        walkInBody.innerHTML = `<tr><td colspan="7" style="text-align:center; padding:20px; color:#c0392b;">Could not reach the server.</td></tr>`;
        onlineBody.innerHTML = "";
    }
}

// MYSQL INTEGRATION: marks the ticket SERVED in the database (was: mutate
// a localStorage array). The row is removed once the server confirms it,
// so a failed request no longer leaves the UI out of sync with the DB.
async function callPatient(queueNum) {
    try {
        const res = await fetch(`${QUEUE_API}/call/${encodeURIComponent(queueNum)}?date=${currentViewingDate}`, { method: 'POST' });
        if (!res.ok) throw new Error("Failed to call patient");

        // Kept for the same-browser display-board tab; a polling refresh
        // (see setInterval below) covers other PCs/monitors too.
        localStorage.setItem('quickmend_serving_now', queueNum);
        localStorage.setItem('quickmend_trigger', Date.now());
        const monitorServing = document.getElementById('monitorServingNumber');
        if (monitorServing) monitorServing.innerText = queueNum;

        await updateQueueUI();
        await updateDashboardStats();
    } catch (err) {
        console.error(err);
        alert("Could not reach the server - the patient was not marked as served. Please try again.");
    }
}

// --- MULTI-WINDOW SYNCHRONIZATION ---
window.addEventListener('storage', (e) => {
    // If a different browser window updates the queue
    if (e.key === 'quickmend_data_by_date' || e.key === 'quickmend_new_patient_trigger') {
        updateQueueUI();
        updateDashboardStats();
    }

    if (e.key === 'quickmend_serving_now') {
        const nextNum = e.newValue || "--";
        const monitorServing = document.getElementById('monitorServingNumber');
        if (monitorServing) monitorServing.innerText = nextNum;
    }

    if (e.key === 'quickmend_upcoming_list') {
        const ticketList = e.newValue ? JSON.parse(e.newValue) : [];
        renderMonitorUpcoming(ticketList);
    }
});

function checkEmptyQueue() {
    const walkInBody = document.getElementById('walkInTableBody');
    const onlineBody = document.getElementById('onlineTableBody');
    if (walkInBody && walkInBody.rows.length === 0) walkInBody.innerHTML = `<tr><td colspan="7" style="text-align: center; padding: 20px; color: #94a3b8; font-style: italic;">No walk-in patients.</td></tr>`;
    if (onlineBody && onlineBody.rows.length === 0) onlineBody.innerHTML = `<tr><td colspan="7" style="text-align: center; padding: 20px; color: #94a3b8; font-style: italic;">No online patients.</td></tr>`;
}

// --- PATIENT FORM SUBMISSIONS (KIOSK) ---

// Age is worked out from the date of birth.
function calcAge(dob) {
    if (!dob) return '';
    const b = new Date(dob + 'T00:00:00');
    if (isNaN(b)) return '';
    const t = new Date();
    let age = t.getFullYear() - b.getFullYear();
    const m = t.getMonth() - b.getMonth();
    if (m < 0 || (m === 0 && t.getDate() < b.getDate())) age--;
    return age >= 0 ? String(age) : '';
}

// Fills the Age box whenever the Date of Birth changes.
function linkDobToAge(dobId, ageId) {
    const dob = document.getElementById(dobId);
    const age = document.getElementById(ageId);
    if (!dob || !age) return;
    dob.max = getTodayString();
    dob.addEventListener('change', () => { age.value = calcAge(dob.value); });
}

document.addEventListener("DOMContentLoaded", function () {
    linkDobToAge('walkInDob', 'walkInAge');
    linkDobToAge('onlineDob', 'onlineAge');
    linkDobToAge('examDob', 'examAge');
    linkDobToAge('viewBday', 'viewAge');
    const preferredDate = document.getElementById('onlineDate');
    if (preferredDate) preferredDate.min = getTodayString(); // no appointments in the past
});

// Sends a registration to the server. Returns the ticket, or null if it failed.
async function submitRegistration(kind, payload) {
    try {
        const res = await fetch(`${QUEUE_API}/${kind}`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            alert(data.error || "Registration failed. Please check the form and try again.");
            return null;
        }
        return data;
    } catch (err) {
        console.error(err);
        alert("Could not reach the server - the patient was not registered. Please try again.");
        return null;
    }
}

document.getElementById('registrationForm').addEventListener('submit', async function (e) {
    e.preventDefault();
    const form = this;
    const val = id => document.getElementById(id).value.trim();

    // The server assigns the queue number and saves the patient's info
    // into Patient Records at the same time.
    const ticket = await submitRegistration('walkin', {
        lastName: val('walkInLastName'),
        firstName: val('walkInFirstName'),
        middleName: val('walkInMiddleName'),
        patientCategory: document.getElementById('walkInType').value || "Regular",
        bday: document.getElementById('walkInDob').value,
        age: document.getElementById('walkInAge').value,
        gender: document.getElementById('walkInGender').value,
        contact: val('walkInContact'),
        address: val('walkInAddress'),
        reasonForVisit: val('walkInReason')
    });
    if (!ticket) return;

    await updateDashboardStats();
    await updateQueueUI();

    // Print physical slip
    printQueueTicket(ticket.queueNum, "Walk-in");

    alert("Walk-in Registered: " + ticket.queueNum + ". Printing Slip...");
    form.reset();
    showWelcome();
});

document.getElementById('onlineRegistrationForm').addEventListener('submit', async function (e) {
    e.preventDefault();
    const form = this;
    const val = id => document.getElementById(id).value.trim();
    const preferredDate = document.getElementById('onlineDate').value;
    const preferredTime = document.getElementById('onlineTime').value;

    if (preferredDate < getTodayString()) {
        alert("Please choose today or a later date for your appointment.");
        return;
    }

    const ticket = await submitRegistration('online', {
        lastName: val('onlineLastName'),
        firstName: val('onlineFirstName'),
        middleName: val('onlineMiddleName'),
        patientCategory: document.getElementById('onlineType').value || "Regular",
        bday: document.getElementById('onlineDob').value,
        age: document.getElementById('onlineAge').value,
        gender: document.getElementById('onlineGender').value,
        contact: val('onlineContact'),
        address: val('onlineAddress'),
        reasonForVisit: val('onlineReason'),
        preferredDate: preferredDate || null,
        preferredTime: preferredTime || null
    });
    if (!ticket) return;

    await updateDashboardStats();
    await updateQueueUI();

    document.getElementById('displayQueueNumber').innerText = ticket.queueNum;
    latestAppointmentRequest = {
        date: formatLongDate(preferredDate),
        time: formatClock(preferredTime)
    };
    document.getElementById('displayAppointment').innerText =
        'Preferred visit: ' + latestAppointmentRequest.date + ' at ' + latestAppointmentRequest.time;
    document.getElementById('queueModal').style.display = 'flex';
    form.reset();
});

// --- DATE VISITATION LOGIC ---
function changeDashboardDate(newDate) {
    if (!newDate) newDate = getTodayString(); // date box was cleared -> go back to today
    currentViewingDate = newDate;
    const filters = ['recordsDateFilter', 'dashboardDateFilter', 'queueDateFilter'];
    filters.forEach(id => {
        const el = document.getElementById(id);
        if (el) el.value = newDate;
    });
    updateTableUI();
    updateSummaryTableUI();
    updateQueueUI();
}

// Previous / next day buttons next to the date box.
function shiftViewingDate(days) {
    const d = new Date(currentViewingDate + 'T00:00:00');
    d.setDate(d.getDate() + days);
    changeDashboardDate(toDateString(d));
}

// Keeps every date box showing the date being viewed (but never overwrites
// a date the person is in the middle of typing).
function syncDateFilters() {
    ['recordsDateFilter', 'dashboardDateFilter', 'queueDateFilter'].forEach(id => {
        const input = document.getElementById(id);
        if (input && document.activeElement !== input && input.value !== currentViewingDate) {
            input.value = currentViewingDate;
        }
    });
}

// --- INITIALIZATION ---
document.addEventListener("DOMContentLoaded", function () {
    // Restores the dashboard if a staff member already has a valid login
    // cookie (e.g. they refreshed the page) instead of forcing a re-login.
    checkExistingSession();

    // Only reset data if it's the first time or explicitly needed
    // resetAllData(); 

    // FIX: dashboard used to show 0/0 after a refresh even though patients
    // were already registered, because stats were never re-rendered from
    // the now-persisted counters.
    updateDashboardStats();

    const today = getTodayString();
    const filters = ['recordsDateFilter', 'dashboardDateFilter', 'queueDateFilter'];
    filters.forEach(id => {
        const el = document.getElementById(id);
        if (el) el.value = today;
    });

    const adminForm = document.getElementById('adminLoginForm');
    if (adminForm) {
        // MYSQL INTEGRATION: credentials are now verified server-side
        // (AuthApiController.Login checks a hashed password in the
        // staff_users table and issues an auth cookie) instead of a
        // hardcoded check the browser could just be told to skip.
        adminForm.addEventListener('submit', async function (e) {
            e.preventDefault();
            const u = document.getElementById('adminUser').value;
            const p = document.getElementById('adminPass').value;
            try {
                const res = await fetch('/api/auth/login', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ username: u, password: p })
                });
                if (!res.ok) { alert("Incorrect Login Details."); return; }
                currentUser = await res.json();
                document.getElementById('adminLoginForm').reset();
                showDashboard();
            } catch (err) {
                console.error(err);
                alert("Could not reach the server. Please try again.");
            }
        });
    }

    const checkupForm = document.getElementById('checkupForm');
    if (checkupForm) {
        checkupForm.addEventListener('submit', async function (e) {
            e.preventDefault();
            const form = this;
            const val = id => document.getElementById(id).value.trim();
            const caseNo = val('examCaseNo');
            if (!linkedRecordId && !caseNo) {
                alert("Please enter the Hospital Case #, or open this form from the patient's profile (Patient Records > View).");
                return;
            }
            const payload = {
                id: linkedRecordId,
                caseNo,
                serviceDate: getTodayString(),
                formType: "Medical Examination",
                bday: val('examDob'),
                age: val('examAge'),
                gender: val('examGender'),
                contact: val('examContact'),
                address: val('examAddress'),
                bloodPressure: val('examBP'),
                temperature: val('examTemp'),
                heartRate: val('examHeartRate'),
                weight: val('examWeight'),
                height: val('examHeight'),
                chiefComplaint: val('examComplaint'),
                diagnosis: val('examDiagnosis'),
                formData: serializeForm(form)
            };
            // Names are only sent for a new patient, or if the nurse/doctor
            // changed the name that was filled in from the profile.
            const fullName = val('examName');
            if (!linkedRecordId || fullName !== examPrefilledName) Object.assign(payload, parseExamName(fullName));

            const saved = await saveFormRecord(compact(payload));
            if (saved) {
                alert("Medical Examination saved to the patient's profile.");
                form.reset();
                examPrefilledName = '';
                await viewPatientRecord(saved.id); // show the profile with the new information
            }
        });
    }
});

// MYSQL INTEGRATION: total/pending counts (and now-serving) are computed
// by QueueApiController.GetStats from the actual rows in the database,
// instead of a totalPatients/pendingQueue variable living in the browser.
async function updateDashboardStats() {
    const totalEl = document.getElementById('count-total');
    const pendingEl = document.getElementById('count-pending');
    if (!totalEl && !pendingEl) return;
    try {
        const res = await fetch(`${QUEUE_API}/stats?date=${getTodayString()}`); // the cards are for today, whatever date is being viewed
        if (!res.ok) throw new Error("Failed to load stats");
        const stats = await res.json();
        totalPatients = stats.total;
        pendingQueue = stats.pending;
        if (totalEl) totalEl.innerText = totalPatients;
        if (pendingEl) pendingEl.innerText = pendingQueue;
        const monitorServing = document.getElementById('monitorServingNumber');
        if (monitorServing && stats.nowServing) monitorServing.innerText = stats.nowServing;
    } catch (err) {
        console.error(err);
    }
}

function printAppointmentRequest() {
    if (!latestAppointmentRequest) return;
    printQueueTicket(
        document.getElementById('displayQueueNumber').innerText,
        'Appointment Request',
        latestAppointmentRequest
    );
}

function closeQueueModal() {
    document.getElementById('queueModal').style.display = 'none';
    latestAppointmentRequest = null;
    showWelcome();
}
// callPatient() now marks a ticket SERVED directly in the database and
// refreshes stats itself, so this no longer needs to track a local counter.
function completePatientConsultation() { updateDashboardStats(); }

// MYSQL INTEGRATION: since the queue now lives in MySQL instead of this
// browser's localStorage, a second PC/terminal needs to poll for changes
// to stay in sync (the old same-browser-only 'storage' event can't see
// changes made on a different machine). Every 5s is frequent enough for a
// clinic queue without hammering the server.
setInterval(() => {
    updateQueueUI();
    updateDashboardStats();
    // Keep Patient Records fresh so newly registered patients appear
    // without a manual refresh (only for roles allowed to see records).
    const recordsTab = document.getElementById('tab-records');
    if (currentUser && ['Admin', 'Nurse', 'Doctor'].includes(currentUser.role) &&
        recordsTab && recordsTab.style.display !== 'none') {
        updateTableUI();
    }
}, 5000);

// ======================================================================
// PATIENT RECORDS (MySQL) - identified by record id
// ======================================================================

// Drops empty values so a blank input never erases data that was already
// saved (for example, the details typed at registration).
function compact(obj) {
    Object.keys(obj).forEach(k => {
        if (obj[k] === undefined || obj[k] === null || obj[k] === '') delete obj[k];
    });
    return obj;
}

// ----------------------------------------------------------------------
// Whole-form saving: every input / textarea / select / radio / checkbox of
// a form is stored (in order) so the form can be shown again, filled in,
// from the patient's profile.
// ----------------------------------------------------------------------
function formControls(form) {
    return Array.from(form.querySelectorAll('input, textarea, select'))
        .filter(el => !['button', 'submit', 'reset', 'file', 'hidden'].includes(el.type));
}

function serializeForm(form) {
    return JSON.stringify(formControls(form).map(el =>
        (el.type === 'checkbox' || el.type === 'radio') ? !!el.checked : el.value));
}

function restoreForm(form, json) {
    let values;
    try { values = JSON.parse(json); } catch (e) { return; }
    if (!Array.isArray(values)) return;
    formControls(form).forEach((el, i) => {
        if (i >= values.length) return;
        if (el.type === 'checkbox' || el.type === 'radio') el.checked = !!values[i];
        else el.value = values[i] == null ? '' : values[i];
    });
}

function parseFormData(text) {
    if (!text) return {};
    try {
        const o = JSON.parse(text);
        return (o && typeof o === 'object') ? o : {};
    } catch (e) { return {}; }
}

// Turns a record from the server into the shape the screens use.
function mapRecord(r) {
    return {
        forms: parseFormData(r.formData),
        id: r.id,
        caseNo: r.caseNo || '',
        queueNum: r.queueNum || '',
        lastName: r.lastName || '',
        firstName: r.firstName || '',
        middleName: r.middleName || '',
        gender: r.gender || '',
        age: r.age || '',
        contact: r.contact || '',
        address: r.address || '',
        bday: r.bday || '',
        formType: r.formType || '',
        patientType: r.patientType || '',
        bloodPressure: r.bloodPressure || '',
        temperature: r.temperature || '',
        heartRate: r.heartRate || '',
        weight: r.weight || '',
        height: r.height || '',
        chiefComplaint: r.chiefComplaint || '',
        diagnosis: r.diagnosis || ''
    };
}

// Loads one day's records into patientFormDataByDate[date][id].details
async function refreshRecordsCache(date) {
    try {
        const res = await fetch(`/api/records?date=${date}`);
        if (!res.ok) throw new Error("Failed to load records");
        const rows = await res.json();
        const dayData = {};
        rows.forEach(r => { dayData[r.id] = { details: mapRecord(r) }; });
        patientFormDataByDate[date] = dayData;
        return dayData;
    } catch (err) {
        console.error(err);
        return patientFormDataByDate[date] || {};
    }
}

function recordIdsNewestFirst(dayData) {
    return Object.keys(dayData).map(Number).sort((a, b) => b - a);
}

async function updateTableUI() {
    const tableBody = document.getElementById('patientRecordsBody');
    if (!tableBody) return;
    const dayData = await refreshRecordsCache(currentViewingDate);
    const ids = recordIdsNewestFirst(dayData);
    syncDateFilters();
    const summary = document.getElementById('recordsDateSummary');
    if (summary) {
        summary.innerText = formatLongDate(currentViewingDate) +
            (currentViewingDate === getTodayString() ? ' (today)' : '') +
            ' - ' + ids.length + (ids.length === 1 ? ' patient' : ' patients');
    }
    if (ids.length === 0) {
        tableBody.innerHTML = `<tr><td colspan="10" style="text-align: center; padding: 20px;">No records found for ${escapeHtml(formatLongDate(currentViewingDate))}.</td></tr>`;
        return;
    }
    tableBody.innerHTML = ids.map(id => {
        const p = dayData[id].details;
        return `
        <tr id="row-${id}">
            <td>${escapeHtml(p.caseNo || '—')}</td>
            <td>${escapeHtml(p.queueNum || '—')}</td>
            <td>${escapeHtml(p.lastName)}</td>
            <td>${escapeHtml(p.firstName)}</td>
            <td>${escapeHtml(p.middleName)}</td>
            <td>${escapeHtml(p.gender)}</td>
            <td>${escapeHtml(p.age || 'N/A')}</td>
            <td>${escapeHtml(p.contact || 'N/A')}</td>
            <td>${escapeHtml(p.formType)}</td>
            <td>
                <button class="btn primary-btn action-btn" onclick="viewPatientRecord(${id})">View</button>
                <button class="btn danger-btn action-btn" onclick="deletePatientRecord(${id})">Delete</button>
            </td>
        </tr>`;
    }).join('');
}

async function updateSummaryTableUI() {
    const summaryBody = document.getElementById('summaryTableBody');
    if (!summaryBody) return;
    const dayData = await refreshRecordsCache(currentViewingDate);
    const ids = recordIdsNewestFirst(dayData);
    syncDateFilters();
    if (ids.length === 0) {
        summaryBody.innerHTML = `<tr><td colspan="8" style="text-align: center; padding: 20px;">No forms stored for ${escapeHtml(currentViewingDate)}.</td></tr>`;
        return;
    }
    summaryBody.innerHTML = ids.map(id => {
        const p = dayData[id].details;
        return `
            <tr>
                <td><strong>${p.caseNo ? '#' + escapeHtml(p.caseNo) : '—'}</strong></td>
                <td>${escapeHtml(p.lastName)}, ${escapeHtml(p.firstName)}</td>
                <td>${escapeHtml(p.age)} / ${escapeHtml(p.gender)}</td>
                <td>${escapeHtml(p.contact || 'N/A')}</td>
                <td>${(Object.keys(p.forms || {}).length ? Object.keys(p.forms) : [p.formType]).filter(Boolean).map(f => `<span class="badge badge-info" style="display:inline-block; margin:1px; background:#e3f2fd; color:#1e4d92; padding:4px 8px; border-radius:4px; font-size:0.75rem;">${escapeHtml(f)}</span>`).join(' ')}</td>
                <td>${escapeHtml(currentViewingDate)}</td>
                <td><span style="color: #2e7d32; font-weight: bold;">SUBMITTED</span></td>
                <td>
                    <button class="btn primary-btn" style="padding: 5px 10px; font-size: 0.7rem;" onclick="viewPatientRecord(${id})">VIEW</button>
                </td>
            </tr>
        `;
    }).join('');
}

// Saves a form (Case Investigation / Pedia / Child Health / Medical Exam)
// to the patient's record. Returns the saved record, or null on failure.
async function saveFormRecord(payload) {
    try {
        const res = await fetch('/api/records', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            alert(data.error || "The record was not saved.");
            return null;
        }
        await updateTableUI();
        return data;
    } catch (err) {
        console.error(err);
        alert("Could not reach the server - the record was not saved. Please try again.");
        return null;
    }
}

// After a form is saved, empty it so the next patient starts with a blank
// form (otherwise the last patient's answers stay on screen).
function clearFormAfterSave(form) {
    form.reset();
    linkedRecordId = null;
    scrollContentToTop(form);
}

// Scrolls only the panel that holds the form back to its top. (Do not use
// scrollIntoView here: the page itself is fixed in place, and scrollIntoView
// also pushes the whole page up, which shows a black bar at the bottom.)
function scrollContentToTop(startEl) {
    let node = startEl.parentElement;
    while (node && node !== document.body && node !== document.documentElement) {
        const overflowY = getComputedStyle(node).overflowY;
        if ((overflowY === 'auto' || overflowY === 'scroll') && node.scrollHeight > node.clientHeight) {
            node.scrollTop = 0;
        }
        node = node.parentElement;
    }
    // keep the page itself exactly where it belongs
    document.documentElement.scrollTop = 0;
    document.body.scrollTop = 0;
}

document.querySelector('.case-form').addEventListener('submit', async function (e) {
    if (this.closest('#tab-childhealth')) return;
    e.preventDefault();
    const form = this;
    const caseNo = document.getElementById('case-num').value.trim();
    if (!linkedRecordId && !caseNo) {
        alert("Please enter the Hospital Case #, or open this form from the patient's profile.");
        return;
    }
    if (!linkedRecordId) currentViewingDate = getTodayString();
    const saved = await saveFormRecord(compact({
        id: linkedRecordId,
        caseNo,
        serviceDate: getTodayString(),
        formType: "Case Investigation",
        lastName: document.getElementById('case-lname').value,
        firstName: document.getElementById('case-fname').value,
        middleName: document.getElementById('case-mname').value,
        gender: document.getElementById('case-gender').value,
        age: document.getElementById('case-age').value,
        contact: document.getElementById('case-contact').value,
        address: document.getElementById('case-address').value,
        bday: document.getElementById('case-bday').value,
        formData: serializeForm(form)
    }));
    if (saved) {
        alert("Record Saved" + (saved.caseNo ? " for Case #" + saved.caseNo : "."));
        clearFormAfterSave(form);
    }
});

document.querySelector('.pedia-form').addEventListener('submit', async function (e) {
    e.preventDefault();
    const form = this;
    const caseNo = document.getElementById('pedia-case-num').value.trim();
    if (!linkedRecordId && !caseNo) {
        alert("Please enter the Hospital Case #, or open this form from the patient's profile.");
        return;
    }
    const saved = await saveFormRecord(compact({
        id: linkedRecordId,
        caseNo,
        serviceDate: getTodayString(),
        formType: "Clinic Pedia Record",
        lastName: document.getElementById('pedia-lname').value,
        firstName: document.getElementById('pedia-fname').value,
        middleName: document.getElementById('pedia-mname').value,
        gender: document.getElementById('pedia-gender').value,
        age: document.getElementById('pedia-age').value,
        contact: document.getElementById('pedia-contact').value,
        formData: serializeForm(form)
    }));
    if (saved) {
        alert("Pedia Record Saved.");
        clearFormAfterSave(form);
    }
});

document.querySelector('#tab-childhealth .case-form').addEventListener('submit', async function (e) {
    e.preventDefault();
    const form = this;
    const caseNo = document.getElementById('child-case-num').value.trim();
    if (!linkedRecordId && !caseNo) {
        alert("Please enter the Hospital Case #, or open this form from the patient's profile.");
        return;
    }
    const saved = await saveFormRecord(compact({
        id: linkedRecordId,
        caseNo,
        serviceDate: getTodayString(),
        formType: "Child Health Record",
        lastName: document.getElementById('child-lname').value,
        firstName: document.getElementById('child-fname').value,
        middleName: document.getElementById('child-mname').value,
        gender: document.getElementById('child-gender').value,
        formData: serializeForm(form)
    }));
    if (saved) {
        alert("Child Health Record Saved.");
        clearFormAfterSave(form);
    }
});

async function deletePatientRecord(id) {
    if (!confirm("Are you sure?")) return;
    try {
        const res = await fetch(`/api/records/${id}`, { method: 'DELETE' });
        if (!res.ok) throw new Error("Delete failed");
        await updateTableUI();
        await updateSummaryTableUI();
    } catch (err) {
        console.error(err);
        alert("Could not reach the server - the record was not deleted. Please try again.");
    }
}

// ----------------------------------------------------------------------
// Patient Records Profile
// ----------------------------------------------------------------------
function setProfileTitle(rec) {
    const label = rec.caseNo ? "Case #" + rec.caseNo : (rec.queueNum ? "Queue " + rec.queueNum : "No case no. yet");
    document.getElementById('dashHeaderTitle').innerText = "Patient Profile: " + label;
}

async function viewPatientRecord(id) {
    let rec = ((patientFormDataByDate[currentViewingDate] || {})[id] || {}).details;
    if (!rec) {
        try {
            const res = await fetch(`/api/records/${id}`);
            if (!res.ok) throw new Error("Not found");
            rec = mapRecord(await res.json());
        } catch (err) {
            console.error(err);
            alert("Could not load this patient's record.");
            return;
        }
    }
    currentProfileId = rec.id;

    const tabs = ['overview', 'records', 'forms', 'pedia', 'childhealth', 'checkup', 'single-record', 'summary'];
    tabs.forEach(tab => { const el = document.getElementById('tab-' + tab) || document.getElementById(tab + '-section'); if (el) el.style.display = 'none'; });

    setProfileTitle(rec);
    const set = (elId, value) => { document.getElementById(elId).value = value || ''; };
    document.getElementById('viewLName').innerText = rec.lastName;
    document.getElementById('viewFName').innerText = rec.firstName;
    document.getElementById('viewMName').innerText = (rec.middleName.length === 1) ? rec.middleName + "." : rec.middleName;
    document.getElementById('viewQueueNum').innerText = rec.queueNum || '--';
    set('viewCaseNum', rec.caseNo);
    set('viewAge', rec.age);
    set('viewGender', rec.gender);
    set('viewContact', rec.contact);
    set('viewAddress', rec.address);
    set('viewBday', rec.bday);
    set('viewBP', rec.bloodPressure);
    set('viewTemp', rec.temperature);
    set('viewHeartRate', rec.heartRate);
    set('viewWeight', rec.weight);
    set('viewHeight', rec.height);
    set('viewComplaint', rec.chiefComplaint);
    set('viewDiagnosis', rec.diagnosis);
    document.getElementById('profileSaveStatus').innerText = '';
    [['caseFormStatus', 'Case Investigation'], ['medicalFormStatus', 'Medical Examination'],
     ['pediaFormStatus', 'Clinic Pedia Record'], ['childFormStatus', 'Child Health Record']].forEach(([spanId, formType]) => {
        const span = document.getElementById(spanId);
        if (span) {
            const saved = !!(rec.forms && rec.forms[formType]);
            span.innerText = saved ? '✔ Saved' : '';
            span.style.color = '#2e7d32';
            span.style.fontWeight = 'bold';
            span.style.fontSize = '0.75rem';
        }
    });

    document.getElementById('tab-single-record').style.display = 'block';
    window.scrollTo(0, 0);
}

// "SAVE PROFILE": case number, details, vital signs and medical assessment.
async function saveProfile() {
    if (!currentProfileId) return;
    const val = elId => document.getElementById(elId).value;
    const status = document.getElementById('profileSaveStatus');
    try {
        const res = await fetch(`/api/records/${currentProfileId}`, {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                caseNo: val('viewCaseNum'),
                address: val('viewAddress'),
                age: val('viewAge'),
                bday: val('viewBday'),
                gender: val('viewGender'),
                contact: val('viewContact'),
                bloodPressure: val('viewBP'),
                temperature: val('viewTemp'),
                heartRate: val('viewHeartRate'),
                weight: val('viewWeight'),
                height: val('viewHeight'),
                chiefComplaint: val('viewComplaint'),
                diagnosis: val('viewDiagnosis')
            })
        });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            alert(data.error || "Could not save the profile.");
            return;
        }
        const rec = mapRecord(data);
        if (!patientFormDataByDate[currentViewingDate]) patientFormDataByDate[currentViewingDate] = {};
        patientFormDataByDate[currentViewingDate][rec.id] = { details: rec };
        document.getElementById('viewCaseNum').value = rec.caseNo;
        setProfileTitle(rec);
        status.innerText = 'Saved';
        setTimeout(() => { status.innerText = ''; }, 3000);
        updateTableUI();
        updateSummaryTableUI();
    } catch (err) {
        console.error(err);
        alert("Could not reach the server - the profile was not saved. Please try again.");
    }
}

function backToRecords() { switchTab('records'); }
function backToProfile() {
    if (currentProfileId) { viewPatientRecord(currentProfileId); }
    else { switchTab('records'); }
}

// "First, Middle, Last" (or just spaces) -> name parts
function parseExamName(full) {
    const text = (full || '').trim();
    if (!text) return {};
    const parts = text.includes(',') ? text.split(',').map(x => x.trim()).filter(Boolean) : text.split(/\s+/);
    if (parts.length === 1) return { lastName: parts[0] };
    if (parts.length === 2) return { firstName: parts[0], lastName: parts[1] };
    return { firstName: parts[0], middleName: parts.slice(1, -1).join(' '), lastName: parts[parts.length - 1] };
}

// Fills the Medical Examination form with what the profile page shows now
// (including anything typed there that has not been saved yet).
function fillExamFormFromProfile() {
    const profile = id => document.getElementById(id).value;
    const put = (id, value) => { document.getElementById(id).value = value || ''; };
    const names = ['viewFName', 'viewMName', 'viewLName']
        .map(id => document.getElementById(id).innerText.trim().replace(/\.$/, ''))
        .filter(Boolean);
    examPrefilledName = names.join(' ');
    put('examName', examPrefilledName);
    put('examCaseNo', profile('viewCaseNum').trim());
    put('examDob', profile('viewBday'));
    put('examAge', profile('viewAge'));
    put('examGender', profile('viewGender'));
    put('examContact', profile('viewContact'));
    put('examAddress', profile('viewAddress'));
    put('examBP', profile('viewBP'));
    put('examTemp', profile('viewTemp'));
    put('examHeartRate', profile('viewHeartRate'));
    put('examWeight', profile('viewWeight'));
    put('examHeight', profile('viewHeight'));
    put('examComplaint', profile('viewComplaint'));
    put('examDiagnosis', profile('viewDiagnosis'));
}

// Opens a patient form from the profile and links it to this patient's record.
async function switchTabFromProfile(tabId) {
    const recordId = currentProfileId;
    const currentCaseNo = document.getElementById('viewCaseNum').value.trim();
    document.getElementById('tab-single-record').style.display = 'none';
    switchTab(tabId);            // this also clears linkedRecordId and the exam form
    linkedRecordId = recordId;   // so set the link after it

    if (tabId === 'forms') { document.getElementById('case-num').value = currentCaseNo; }
    else if (tabId === 'pedia') { document.getElementById('pedia-case-num').value = currentCaseNo; }
    else if (tabId === 'childhealth') { document.getElementById('child-case-num').value = currentCaseNo; }
    else if (tabId === 'checkup') { fillExamFormFromProfile(); }

    // Bring back what was saved earlier in this form for this patient.
    const formInfo = {
        forms: ['Case Investigation', document.querySelector('#tab-forms .case-form')],
        pedia: ['Clinic Pedia Record', document.querySelector('.pedia-form')],
        childhealth: ['Child Health Record', document.querySelector('#tab-childhealth .case-form')],
        checkup: ['Medical Examination', document.getElementById('checkupForm')]
    }[tabId];
    if (!formInfo || !formInfo[1]) return;
    try {
        const res = await fetch(`/api/records/${recordId}`);
        if (!res.ok) return;
        const rec = mapRecord(await res.json());
        const savedForm = rec.forms[formInfo[0]];
        if (!savedForm || linkedRecordId !== recordId) return;
        restoreForm(formInfo[1], savedForm);
        // the profile's own values (case no., details, vitals) are the newest
        if (tabId === 'forms') document.getElementById('case-num').value = currentCaseNo;
        else if (tabId === 'pedia') document.getElementById('pedia-case-num').value = currentCaseNo;
        else if (tabId === 'childhealth') document.getElementById('child-case-num').value = currentCaseNo;
        else if (tabId === 'checkup') fillExamFormFromProfile();
    } catch (err) { console.error(err); }
}