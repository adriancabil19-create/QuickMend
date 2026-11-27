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
        alert("Your session is no longer valid. Please log in again.");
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
let appointmentOverviewStartDate = getTodayString();
let lastQueueSnapshot = null;
let lastCallOrderSnapshot = null;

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

    updateDashboardStats();
    updateQueueUI();
    updateTableUI();
}

// --- THERMAL PRINTER LOGIC ---
// appointment: { date, time?, confirmed? } for online tickets.
// note: extra line under the number (e.g. "Patients ahead of you: 3").
function printQueueTicket(queueNumber, type, appointment = null, note = null) {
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
                    /* Xprinter XP-58: 58mm roll, ~48mm printable width */
                    @page { margin: 0; size: 58mm auto; }
                    html, body {
                        margin: 0; padding: 0; height: auto;
                    }
                    body { 
                        padding: 2mm; width: 48mm; box-sizing: border-box;
                        font-family: 'Courier New', monospace; text-align: center;
                    }
                    .header { font-size: 1.1rem; font-weight: bold; }
                    .type { font-size: 0.8rem; text-transform: uppercase; margin-bottom: 5px; }
                    .divider { border-top: 1px dashed #000; margin: 5px 0; }
                    .number { font-size: 2.4rem; font-weight: 900; line-height: 1; margin: 5px 0; }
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
                ${note ? `<div class="appointment">${escapeHtml(note)}</div><div class="divider"></div>` : ''}
                ${appointment
                    ? `<div class="appointment">Visit date:<br>${escapeHtml(appointment.date)}${appointment.time ? `<br>Time: <strong>${escapeHtml(appointment.time)}</strong>` : ''}</div><div class="divider"></div>`
                    : ''}
                <div class="footer">
                    ${appointment
                    ? (appointment.confirmed
                        ? 'Confirmed appointment. Please check in at the reception when you arrive.<br>'
                        : 'Request only. The receptionist will call you to set your appointment time.<br>')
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
    // Nurse/Doctor get a read-only view of the queue (the "nurse's panel").
    Nurse: ['nav-queue', 'nav-forms', 'nav-records', 'nav-summary'],
    Doctor: ['nav-queue', 'nav-forms', 'nav-records', 'nav-summary'],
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
    const sections = ['overview', 'forms', 'pedia', 'childhealth', 'checkup', 'records', 'single-record', 'queue', 'summary', 'manageusers'];

    sections.forEach(s => {
        const el = document.getElementById('tab-' + s) || document.getElementById(s + '-section') || document.getElementById(s);
        if (el) el.style.display = 'none';
    });

    document.querySelectorAll('.menu-item').forEach(m => m.classList.remove('active'));
    const title = document.getElementById('dashHeaderTitle');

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
    } else if (tabId === 'checkup') {
        const checkupSec = document.getElementById('checkup-section');
        if (checkupSec) checkupSec.style.display = 'block';
        title.innerText = "Medical Examination Form";
        const navCheckup = document.getElementById('nav-checkup');
        if (navCheckup) navCheckup.classList.add('active');
    } else if (tabId === 'records') {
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

// --- QUEUE LOGIC ---
// Walk-in and online are two separate lanes, each with its own numbering
// (W-xx / ON-xx), its own "now serving" and its own list. Order is decided
// by the server (QueueApiController.GetQueue):
//   walk-in : priority patients first, then first come first served
//   online  : checked-in patients by arrival (priority first), then
//             bookings not yet here, then requests to confirm
const PRIORITY_CATEGORIES = ["Senior Citizen", "PWD", "Pregnant"];

const STATUS_TEXT = {
    PENDING: 'TO CONFIRM',
    CONFIRMED: 'BOOKED',
    WAITING: 'IN LINE',
    SERVED: 'SERVED',
    NO_SHOW: 'NO-SHOW',
    CANCELLED: 'CANCELLED',
    DECLINED: 'DECLINED'
};

// "2026-11-20" -> "Nov 20, 2026"
function formatLongDate(dateStr) {
    if (!dateStr) return '';
    const d = new Date(String(dateStr).substring(0, 10) + 'T00:00:00');
    return isNaN(d) ? '' : d.toLocaleDateString([], { month: 'short', day: 'numeric', year: 'numeric' });
}

function ticketDate(p) {
    return String(p.serviceDate || '').substring(0, 10);
}

// "09:30:00" -> "9:30 AM"
function formatTime(ts) {
    if (!ts) return '';
    const [h, m] = String(ts).split(':').map(Number);
    if (isNaN(h)) return '';
    return new Date(2000, 0, 1, h, m || 0).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' });
}

const ONLINE_GRACE_MINUTES = 30; // same as QueueApiController.OnlineGracePeriod

// Online lane: the appointment time the receptionist set.
function appointmentCell(p) {
    if (!p.scheduledTime) {
        return '<span style="color:#6a1b9a;">Not set yet</span>'
            + `<small class="q-sub">Requested ${escapeHtml(new Date(p.createdAt).toLocaleString([], { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }))}</small>`;
    }
    return `<strong>${escapeHtml(formatTime(p.scheduledTime))}</strong>`;
}

// A confirmed appointment for today whose time passed the grace period
// and the patient still hasn't checked in.
function isLate(p) {
    if (p.status !== 'CONFIRMED' || !p.scheduledTime || ticketDate(p) !== getTodayString()) return false;
    const [h, m] = String(p.scheduledTime).split(':').map(Number);
    const at = new Date();
    at.setHours(h, m || 0, 0, 0);
    return Date.now() - at.getTime() > ONLINE_GRACE_MINUTES * 60000;
}

// Name plus the contact number (tap to call) and reason for visit.
function patientCell(p) {
    const phone = p.contact ? String(p.contact) : '';
    const tel = phone.replace(/[^\d+]/g, '');
    return `${escapeHtml(p.patientName)}`
        + (phone ? `<small class="q-sub">&#128222; <a href="tel:${escapeAttr(tel)}">${escapeHtml(phone)}</a></small>` : '')
        + (p.reasonForVisit ? `<small class="q-sub">${escapeHtml(p.reasonForVisit)}</small>` : '');
}

// Only Admin/Receptionist control the queue; Nurse/Doctor view it.
function canControlQueue() {
    return !!currentUser && ['Admin', 'Receptionist'].includes(currentUser.role);
}

function statusLabel(p) {
    const s = p.status;
    return `<span class="q-status q-status-${escapeAttr(s)}">${escapeHtml(STATUS_TEXT[s] || s)}</span>`
        + (isLate(p) ? '<span class="q-late">LATE – not checked in</span>' : '');
}

function scheduleBtn(label, cls, mode, p, title) {
    return `<button type="button" class="btn q-btn ${cls}" title="${escapeAttr(title)}"
        onclick="openScheduleDialog('${mode}', '${escapeAttr(p.queueNum)}', '${escapeAttr(ticketDate(p))}')">${label}</button>`;
}

function qBtn(label, cls, op, p, title) {
    return `<button type="button" class="btn q-btn ${cls}" title="${escapeAttr(title || '')}"
        onclick="queueAction('${escapeAttr(op)}', '${escapeAttr(p.queueNum)}', '${escapeAttr(ticketDate(p))}')">${label}</button>`;
}

function reprintBtn(p) {
    return `<button type="button" class="btn q-btn q-btn-outline" title="Print this ticket again"
        onclick="reprintTicket('${escapeAttr(p.queueNum)}', '${escapeAttr(ticketDate(p))}')">REPRINT</button>`;
}

// The buttons a ticket gets depend on its status (same rules the server enforces).
function queueActions(p) {
    if (!canControlQueue()) return '<span style="color:#94a3b8;">View only</span>';
    const isToday = ticketDate(p) === getTodayString();
    const b = [];
    switch (p.status) {
        case 'PENDING':
            b.push(scheduleBtn('SET TIME &amp; CONFIRM', 'q-btn-green', 'confirm', p, 'Call the patient, agree on a time, then confirm'));
            b.push(qBtn('DECLINE', 'q-btn-danger', 'decline', p, 'Invalid or duplicate request, or the date is not possible'));
            break;
        case 'CONFIRMED':
            if (isToday) b.push(qBtn('CHECK IN', 'q-btn-green', 'checkin', p, 'Patient has arrived - put them in the online lane'));
            b.push(scheduleBtn('CHANGE TIME', 'q-btn-outline', 'reschedule', p, 'Give the patient a different appointment time'));
            b.push(qBtn('NO-SHOW', 'q-btn-danger', 'noshow', p, 'Patient did not come'));
            b.push(qBtn('CANCEL', 'q-btn-danger', 'cancel', p, 'Patient cancelled'));
            break;
        case 'WAITING':
            b.push(qBtn('CALL', 'q-btn-outline', 'call', p, 'Call this patient now (out of the suggested order)'));
            b.push(qBtn('NO-SHOW', 'q-btn-danger', 'noshow', p, 'Patient did not answer when called'));
            b.push(qBtn('CANCEL', 'q-btn-danger', 'cancel', p, 'Patient left / cancelled'));
            break;
        case 'NO_SHOW':
        case 'CANCELLED':
            if (isToday) b.push(qBtn('RE-QUEUE', 'q-btn-outline', 'restore', p, 'Patient is here now - put them back in line'));
            break;
    }
    if (['PENDING', 'CONFIRMED', 'WAITING'].includes(p.status)) b.push(reprintBtn(p));
    return `<div class="q-actions">${b.join('')}</div>`;
}

function emptyRow(tbody, cols, text) {
    tbody.innerHTML = `<tr><td colspan="${cols}" class="queue-empty">${text}</td></tr>`;
}

function categoryCell(p) {
    return escapeHtml(p.patientCategory)
        + (PRIORITY_CATEGORIES.includes(p.patientCategory) ? ' <span title="Priority lane" style="color:#e74c3c;">&#9733;</span>' : '');
}

function renderWalkInRows(tbody, list) {
    if (list.length === 0) return emptyRow(tbody, 6, 'No walk-in patients in line.');
    tbody.innerHTML = list.map(p => `
        <tr>
            <td><strong>${escapeHtml(p.queueNum)}</strong></td>
            <td>${patientCell(p)}</td>
            <td>${categoryCell(p)}</td>
            <td>${escapeHtml(new Date(p.createdAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }))}</td>
            <td>${statusLabel(p)}</td>
            <td>${queueActions(p)}</td>
        </tr>`).join('');
}

function renderOnlineRows(tbody, list) {
    if (list.length === 0) return emptyRow(tbody, 7, 'No online patients.');
    tbody.innerHTML = list.map(p => `
        <tr>
            <td><strong>${escapeHtml(p.queueNum)}</strong></td>
            <td>${patientCell(p)}</td>
            <td>${categoryCell(p)}</td>
            <td class="online-reason">${escapeHtml(p.reasonForVisit || 'Not provided')}</td>
            <td>${appointmentCell(p)}</td>
            <td>${statusLabel(p)}</td>
            <td>${queueActions(p)}</td>
        </tr>`).join('');
}

function renderClosedRows(tbody, list) {
    if (list.length === 0) return emptyRow(tbody, 7, 'None.');
    tbody.innerHTML = list.map(p => `
        <tr>
            <td><strong>${escapeHtml(p.queueNum)}</strong></td>
            <td>${patientCell(p)}</td>
            <td>${escapeHtml(p.ticketType)}</td>
            <td>${statusLabel(p)}</td>
            <td>${escapeHtml(p.statusNote || '—')}</td>
            <td>${p.statusUpdatedAt ? escapeHtml(new Date(p.statusUpdatedAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })) : ''}${p.statusUpdatedBy ? ' · ' + escapeHtml(p.statusUpdatedBy) : ''}</td>
            <td>${queueActions(p)}</td>
        </tr>`).join('');
}

function setText(id, value) {
    const el = document.getElementById(id);
    if (el) el.innerText = value;
}

// Search box and the "view only" note depend on the logged-in role.
function applyQueueRoleUI() {
    const searchCard = document.getElementById('queueSearchCard');
    if (searchCard) searchCard.style.display = canControlQueue() ? '' : 'none';
    const callNextCard = document.getElementById('callNextCard');
    if (callNextCard) callNextCard.style.display = canControlQueue() ? '' : 'none';
    const appointmentOverview = document.getElementById('appointmentOverview');
    if (appointmentOverview) appointmentOverview.style.display = canControlQueue() ? '' : 'none';
    setText('queueRoleNote', currentUser && !canControlQueue()
        ? 'View only - the receptionist calls and updates patients.' : '');
}

let appointmentOverviewLastRefresh = 0;
let appointmentOverviewRequest = null;

function renderAppointmentDays(summary) {
    const daysElement = document.getElementById('appointmentDays');
    if (!daysElement) return;

    const byDate = new Map(summary.map(day => [day.date, day]));
    const today = getTodayString();
    const rangeStart = new Date(`${appointmentOverviewStartDate}T00:00:00`);
    const rangeEnd = new Date(rangeStart);
    rangeEnd.setDate(rangeEnd.getDate() + 6);
    const rangeLabel = `${rangeStart.toLocaleDateString(undefined, { month: 'short', day: 'numeric' })} – ${rangeEnd.toLocaleDateString(undefined, { month: 'short', day: 'numeric', year: 'numeric' })}`;
    setText('appointmentOverviewRange', rangeLabel);
    const days = Array.from({ length: 7 }, (_, index) => {
        const date = new Date(`${appointmentOverviewStartDate}T00:00:00`);
        date.setDate(date.getDate() + index);
        const dateValue = toDateString(date);
        const day = byDate.get(dateValue) || { pending: 0, scheduled: 0, checkedIn: 0 };
        const weekday = date.toLocaleDateString(undefined, { weekday: 'short' });
        const monthAndDay = date.toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
        const pending = Number(day.pending) || 0;
        const scheduled = Number(day.scheduled) || 0;
        const checkedIn = Number(day.checkedIn) || 0;
        const selected = currentViewingDate === dateValue;
        const requestLabel = pending === 1 ? '1 needs review' : `${pending} need review`;
        const visitLabel = `${scheduled} scheduled · ${checkedIn} checked in`;

        return `<button type="button" class="appointment-day-card${selected ? ' selected' : ''}${pending ? ' has-pending' : ''}"
                    data-appointment-date="${dateValue}" aria-pressed="${selected}"
                    aria-label="${dateValue === today ? 'Today' : weekday} ${monthAndDay}: ${requestLabel}, ${visitLabel}">
                    <span class="appointment-day-name">${dateValue === today ? 'Today' : escapeHtml(weekday)}</span>
                    <strong class="appointment-day-date">${escapeHtml(monthAndDay)}</strong>
                    <span class="appointment-pending-count">${escapeHtml(requestLabel)}</span>
                    <span class="appointment-booked-count">${escapeHtml(visitLabel)}</span>
                </button>`;
    });
    daysElement.innerHTML = days.join('');

    if (!daysElement.dataset.clickBound) {
        daysElement.addEventListener('click', event => {
            const button = event.target.closest('[data-appointment-date]');
            if (!button || !daysElement.contains(button)) return;
            changeDashboardDate(button.dataset.appointmentDate);
            const onlineLane = document.getElementById('queueOnlineLane');
            if (onlineLane) onlineLane.scrollIntoView({ behavior: 'smooth', block: 'start' });
        });
        daysElement.dataset.clickBound = 'true';
    }
}

async function updateAppointmentOverview() {
    if (!canControlQueue()) {
        const badge = document.getElementById('queuePendingBadge');
        if (badge) badge.style.display = 'none';
        return;
    }
    if (appointmentOverviewRequest) {
        await appointmentOverviewRequest;
        if (Date.now() - appointmentOverviewLastRefresh < 30000) return;
    }
    if (Date.now() - appointmentOverviewLastRefresh < 30000) return;

    appointmentOverviewLastRefresh = Date.now();
    appointmentOverviewRequest = (async () => {
        try {
            const res = await fetch(`${QUEUE_API}/appointments/summary?from=${appointmentOverviewStartDate}&days=7`);
            if (!res.ok) throw new Error('Failed to load appointment date summary.');
            const result = await res.json();
            const summary = result.days || [];
            renderAppointmentDays(summary);

            const rangePending = summary.reduce((total, day) => total + (Number(day.pending) || 0), 0);
            const pendingTotal = Number(result.pendingTotal) || 0;
            const badge = document.getElementById('queuePendingBadge');
            if (badge) {
                badge.textContent = pendingTotal > 99 ? '99+' : String(pendingTotal);
                badge.style.display = pendingTotal ? 'inline-flex' : 'none';
                badge.setAttribute('aria-label', `${pendingTotal} online requests need review`);
            }
            const outsideRange = Math.max(0, pendingTotal - rangePending);
            const rangeMessage = rangePending
                ? `${rangePending} online request${rangePending === 1 ? '' : 's'} need review in these dates.`
                : 'No online requests are waiting for review in these dates.';
            setText('appointmentOverviewStatus', outsideRange
                ? `${rangeMessage} ${outsideRange} more pending request${outsideRange === 1 ? '' : 's'} exist on other dates; use the arrows to find them.`
                : rangeMessage);
        } catch (err) {
            console.error(err);
            setText('appointmentOverviewStatus', 'Could not refresh appointment counts for this date range. Please check the connection and try again.');
        }
    })();

    try {
        await appointmentOverviewRequest;
    } finally {
        appointmentOverviewRequest = null;
    }
}

function shiftAppointmentOverview(days) {
    const start = new Date(`${appointmentOverviewStartDate}T00:00:00`);
    start.setDate(start.getDate() + days);
    appointmentOverviewStartDate = toDateString(start);
    appointmentOverviewLastRefresh = 0;
    updateAppointmentOverview();
}

function showAppointmentOverviewToday() {
    appointmentOverviewStartDate = getTodayString();
    appointmentOverviewLastRefresh = 0;
    updateAppointmentOverview();
}

// MYSQL INTEGRATION: pulls the current queue straight from the database,
// so every terminal/PC (and the display monitor) sees the same lists.
async function updateQueueUI() {
    const walkInBody = document.getElementById('walkInTableBody');
    const onlineBody = document.getElementById('onlineTableBody');
    const closedBody = document.getElementById('closedTableBody');
    if (!walkInBody || !onlineBody) return;
    applyQueueRoleUI();

    const date = currentViewingDate;
    try {
        const res = await fetch(`${QUEUE_API}?date=${encodeURIComponent(date)}`);
        if (!res.ok) throw new Error("Failed to load queue");
        const data = await res.json();
        lastQueueSnapshot = { date, data };
        const walkIn = data.walkIn || [];
        const online = data.online || [];
        const closed = data.closed || [];
        renderWalkInRows(walkInBody, walkIn);
        renderOnlineRows(onlineBody, online);
        if (closedBody) renderClosedRows(closedBody, closed);
        setText('laneWalkInCount', walkIn.length);
        setText('laneOnlineCount', online.filter(p => p.status === 'WAITING').length);
        setText('laneOnlineBooked', online.filter(p => p.status === 'CONFIRMED').length);
        setText('laneOnlineToConfirm', online.filter(p => p.status === 'PENDING').length);
        setText('laneClosedCount', closed.length);
        if (canControlQueue()) updateCallNextPreview(date);
    } catch (err) {
        console.error(err);
        walkInBody.innerHTML = `<tr><td colspan="6" class="queue-empty" style="color:#c0392b;">Could not reach the server.</td></tr>`;
        onlineBody.innerHTML = `<tr><td colspan="7" class="queue-empty" style="color:#c0392b;">Could not reach the server.</td></tr>`;
    }
    updateAppointmentOverview();
}

const QUEUE_ACTION_TEXT = {
    call: null,
    // confirm / reschedule go through the appointment-time dialog below
    decline: n => `Decline online request ${n}? It will not be queued.`,
    checkin: n => `Check in ${n}? The patient is here and joins the online lane.`,
    noshow: n => `Mark ${n} as NO-SHOW? They leave the line. You can re-queue them today if they come back.`,
    cancel: n => `Cancel ${n}? They leave the line. You can re-queue them today if they come back.`,
    restore: n => `Put ${n} back in line? Use this when the patient has arrived.`
};
const NEEDS_REASON = ['decline', 'noshow', 'cancel'];

// One entry point for every status change. The server re-checks that the
// change is allowed, so a stale screen can't call or close a ticket twice.
async function queueAction(op, queueNum, date) {
    if (!(op in QUEUE_ACTION_TEXT)) return;
    const ask = QUEUE_ACTION_TEXT[op];
    let body;
    if (ask) {
        if (NEEDS_REASON.includes(op)) {
            const reason = prompt(ask(queueNum) + "\n\nReason (optional):", "");
            if (reason === null) return; // pressed Cancel
            body = JSON.stringify({ reason: reason.trim() || null });
        } else if (!confirm(ask(queueNum))) {
            return;
        }
    }
    try {
        const res = await fetch(`${QUEUE_API}/${op}/${encodeURIComponent(queueNum)}?date=${encodeURIComponent(date || currentViewingDate)}`, {
            method: 'POST',
            headers: body ? { 'Content-Type': 'application/json' } : undefined,
            body
        });
        if (!res.ok) {
            const err = await res.json().catch(() => ({}));
            alert(err.error || "Could not update the ticket. Please try again.");
        }
    } catch (err) {
        console.error(err);
        alert("Could not reach the server - nothing was changed. Please try again.");
    }
    await updateQueueUI();
    await updateDashboardStats();
    if (lastQueueSearch) await runQueueSearch(lastQueueSearch);
}

// --- APPOINTMENT TIME (online) ---
// The receptionist calls the patient on the number they registered with,
// agrees on a time on the requested date, then confirms with that time.
let scheduleTarget = null; // { mode: 'confirm' | 'reschedule', queueNum, date }

function scheduleCallOrderMarkup(callOrder) {
    return callOrder.length
        ? callOrder.map((t, index) => `
            <li><strong>${index + 1}. ${escapeHtml(t.ticketType)} ${escapeHtml(t.queueNum)}</strong>
                — ${escapeHtml(t.patientName)} <span class="schedule-order-reason">${escapeHtml(t.reason)}</span>
            </li>`).join('')
        : '<li>No patients are currently waiting to be called for this date.</li>';
}

async function findTicket(queueNum, date) {
    let p = lastSearchResults.find(t => t.queueNum === queueNum && ticketDate(t) === date);
    if (p) return p;
    const res = await fetch(`${QUEUE_API}?date=${encodeURIComponent(date)}`);
    if (!res.ok) return null;
    const data = await res.json();
    return [...(data.walkIn || []), ...(data.online || []), ...(data.closed || [])].find(t => t.queueNum === queueNum) || null;
}

async function openScheduleDialog(mode, queueNum, date) {
    const dlg = document.getElementById('scheduleDialog');
    if (!dlg) return;
    const activeTarget = { mode, queueNum, date };
    scheduleTarget = activeTarget;
    setText('scheduleTitle', mode === 'confirm' ? `Set appointment time – ${queueNum}` : `Change appointment time – ${queueNum}`);
    setText('schedulePatient', 'Loading patient details…');
    setText('scheduleDate', formatLongDate(date));
    const schedulePhone = document.getElementById('schedulePhone');
    schedulePhone.innerText = '';
    schedulePhone.href = '#';
    setText('scheduleReason', '');
    document.getElementById('scheduleTaken').innerHTML = '<li>Loading appointment times…</li>';
    setText('scheduleWalkInCount', '');
    document.getElementById('scheduleCallOrder').innerHTML = '<li>Loading call order…</li>';
    document.getElementById('scheduleTime').value = '';
    document.getElementById('scheduleNote').value = '';
    setText('scheduleError', '');
    const saveButton = document.getElementById('scheduleSave');
    saveButton.disabled = true;
    saveButton.innerText = 'LOADING...';
    dlg.showModal();
    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    if (scheduleTarget !== activeTarget || !dlg.open) return;

    let p, dayList = [], dayData, callOrder = null;
    try {
        if (lastQueueSnapshot && lastQueueSnapshot.date === date) {
            dayData = lastQueueSnapshot.data;
            callOrder = lastCallOrderSnapshot && lastCallOrderSnapshot.date === date
                ? lastCallOrderSnapshot.items
                : null;
        } else {
            const queryDate = encodeURIComponent(date);
            const [queueRes, nextRes] = await Promise.all([
                fetch(`${QUEUE_API}?date=${queryDate}`),
                fetch(`${QUEUE_API}/next?date=${queryDate}`)
            ]);
            if (!queueRes.ok || !nextRes.ok)
                throw new Error('Could not load the queue and call-order preview.');
            [dayData, callOrder] = await Promise.all([queueRes.json(), nextRes.json()]);
        }
        dayList = dayData.online || [];
        p = dayList.find(t => t.queueNum === queueNum) || await findTicket(queueNum, date);
    } catch (err) {
        console.error(err);
        if (scheduleTarget === activeTarget)
            setText('scheduleError', 'Could not load the appointment and walk-in schedule. Please refresh and try again.');
        return;
    }
    if (scheduleTarget !== activeTarget || !dlg.open) return;
    if (!p) {
        setText('scheduleError', 'Ticket not found. Refresh the queue and try again.');
        return;
    }

    setText('schedulePatient', p.patientName);
    const phone = p.contact || '';
    const tel = document.getElementById('schedulePhone');
    tel.innerText = phone || 'No contact number on file';
    tel.href = phone ? 'tel:' + phone.replace(/[^\d+]/g, '') : '#';
    setText('scheduleReason', p.reasonForVisit || '—');

    // Times already given out that day, so two patients are not booked on top of each other.
    const taken = dayList
        .filter(t => t.scheduledTime && t.queueNum !== queueNum && ['CONFIRMED', 'WAITING'].includes(t.status))
        .sort((a, b) => String(a.scheduledTime).localeCompare(String(b.scheduledTime)));
    document.getElementById('scheduleTaken').innerHTML = taken.length
        ? taken.map(t => `<li><strong>${escapeHtml(formatTime(t.scheduledTime))}</strong> – ${escapeHtml(t.queueNum)} ${escapeHtml(t.patientName)}</li>`).join('')
        : '<li>None yet.</li>';

    const waitingWalkIns = (dayData.walkIn || []).filter(t => t.status === 'WAITING');
    const walkInCount = waitingWalkIns.length;
    setText('scheduleWalkInCount', `${walkInCount} walk-in${walkInCount === 1 ? '' : 's'} currently waiting.`);
    const callOrderList = document.getElementById('scheduleCallOrder');
    if (callOrder) {
        callOrderList.innerHTML = scheduleCallOrderMarkup(callOrder);
    } else {
        callOrderList.innerHTML = '<li>Refreshing the current call order…</li>';
        fetch(`${QUEUE_API}/next?date=${encodeURIComponent(date)}`)
            .then(res => {
                if (!res.ok) throw new Error('Could not refresh the call order.');
                return res.json();
            })
            .then(items => {
                lastCallOrderSnapshot = { date, items };
                if (scheduleTarget === activeTarget && dlg.open)
                    callOrderList.innerHTML = scheduleCallOrderMarkup(items);
            })
            .catch(err => {
                console.error(err);
                if (scheduleTarget === activeTarget && dlg.open)
                    callOrderList.innerHTML = '<li>Could not refresh the call order.</li>';
            });
    }

    const timeInput = document.getElementById('scheduleTime');
    timeInput.value = p.scheduledTime ? String(p.scheduledTime).substring(0, 5) : '';
    document.getElementById('scheduleNote').value = '';
    setText('scheduleError', '');
    saveButton.disabled = false;
    saveButton.innerText = mode === 'confirm' ? 'CONFIRM APPOINTMENT' : 'SAVE NEW TIME';
    timeInput.focus();
}

function closeScheduleDialog() {
    const dlg = document.getElementById('scheduleDialog');
    if (dlg && dlg.open) dlg.close();
    scheduleTarget = null;
}

async function saveSchedule(e) {
    e.preventDefault();
    if (!scheduleTarget) return;
    const time = document.getElementById('scheduleTime').value;
    if (!time) { setText('scheduleError', 'Set the time you agreed with the patient.'); return; }
    if (scheduleTarget.date === getTodayString()) {
        const [h, m] = time.split(':').map(Number);
        const at = new Date(); at.setHours(h, m, 0, 0);
        if (at < new Date(Date.now() - 5 * 60000) &&
            !confirm(`${formatTime(time)} has already passed today. Use this time anyway?`)) return;
    }
    // Warn (not block) if another patient already has this exact time.
    const clash = Array.from(document.querySelectorAll('#scheduleTaken strong'))
        .some(el => el.innerText === formatTime(time));
    if (clash && !confirm(`Another patient already has ${formatTime(time)}. Book this patient at the same time anyway?`)) return;

    const { mode, queueNum, date } = scheduleTarget;
    const saveButton = document.getElementById('scheduleSave');
    if (saveButton.disabled) return;
    saveButton.disabled = true;
    saveButton.innerText = 'SAVING...';
    try {
        const res = await fetch(`${QUEUE_API}/${mode}/${encodeURIComponent(queueNum)}?date=${encodeURIComponent(date)}`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ time, note: document.getElementById('scheduleNote').value.trim() || null })
        });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) { setText('scheduleError', data.error || 'Could not save. Please try again.'); return; }
    } catch (err) {
        console.error(err);
        setText('scheduleError', 'Could not reach the server - nothing was saved.');
        return;
    } finally {
        saveButton.disabled = false;
        saveButton.innerText = mode === 'confirm' ? 'CONFIRM APPOINTMENT' : 'SAVE NEW TIME';
    }
    closeScheduleDialog();
    await Promise.all([updateQueueUI(), updateDashboardStats()]);
    if (lastQueueSearch) await runQueueSearch(lastQueueSearch);
}

(function wireScheduleDialog() {
    const form = document.getElementById('scheduleForm');
    if (form) form.addEventListener('submit', saveSchedule);
    const cancel = document.getElementById('scheduleCancel');
    if (cancel) cancel.addEventListener('click', closeScheduleDialog);
})();

// --- CALL NEXT PATIENT (both lanes) ---
// The server picks the patient (QueueApiController.CallNext) so every PC
// follows the same rule: a late online patient's slot goes to the next
// person waiting instead of leaving the doctor idle.
async function updateCallNextPreview(date = currentViewingDate) {
    const el = document.getElementById('callNextPreview');
    if (!el) return;
    try {
        const res = await fetch(`${QUEUE_API}/next?date=${encodeURIComponent(date)}`);
        if (!res.ok) throw new Error('next failed');
        const list = await res.json();
        lastCallOrderSnapshot = { date, items: list };
        el.innerHTML = list.length
            ? list.slice(0, 3).map((p, i) => `${i === 0 ? '<strong>' : ''}${escapeHtml(p.queueNum)} ${escapeHtml(p.patientName)}${i === 0 ? '</strong>' : ''} <small style="color:#64748b;">(${escapeHtml(p.reason)})</small>`).join(' &rarr; ')
            : 'No one in line yet.';
    } catch (err) {
        el.innerText = '--';
    }
}

async function callNextPatient() {
    const out = document.getElementById('callNextResult');
    try {
        const res = await fetch(`${QUEUE_API}/call-next?date=${currentViewingDate}`, { method: 'POST' });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            if (out) { out.style.color = '#c0392b'; out.innerText = data.error || 'Could not call the next patient.'; }
        } else if (out) {
            out.style.color = '#2e7d32';
            out.innerText = `Now serving ${data.ticket.queueNum} - ${data.ticket.patientName} (${data.reason})`;
        }
    } catch (err) {
        console.error(err);
        if (out) { out.style.color = '#c0392b'; out.innerText = 'Could not reach the server - nobody was called.'; }
    }
    await updateQueueUI();
    await updateDashboardStats();
}

// Kept for older callers.
function callPatient(queueNum) { return queueAction('call', queueNum, currentViewingDate); }

// --- FIND A PATIENT (forgot / lost ticket) ---
let lastQueueSearch = '';
let lastSearchResults = [];

async function runQueueSearch(term) {
    const wrap = document.getElementById('queueSearchResults');
    const body = document.getElementById('queueSearchBody');
    const clearBtn = document.getElementById('queueSearchClear');
    if (!wrap || !body) return;
    lastQueueSearch = term;
    wrap.style.display = 'block';
    if (clearBtn) clearBtn.style.display = '';
    body.innerHTML = `<tr><td colspan="7" class="queue-empty">Searching…</td></tr>`;
    try {
        const res = await fetch(`${QUEUE_API}/search?q=${encodeURIComponent(term)}`);
        const data = await res.json().catch(() => null);
        if (!res.ok) {
            body.innerHTML = `<tr><td colspan="7" class="queue-empty" style="color:#c0392b;">${escapeHtml((data && data.error) || 'Search failed.')}</td></tr>`;
            return;
        }
        lastSearchResults = data || [];
        if (lastSearchResults.length === 0) {
            body.innerHTML = `<tr><td colspan="7" class="queue-empty">No tickets found for "${escapeHtml(term)}" in the last 7 days or upcoming bookings.</td></tr>`;
            return;
        }
        body.innerHTML = lastSearchResults.map(p => `
            <tr>
                <td>${escapeHtml(formatLongDate(ticketDate(p)))}${ticketDate(p) === getTodayString() ? ' <strong>(today)</strong>' : ''}</td>
                <td><strong>${escapeHtml(p.queueNum)}</strong></td>
                <td>${patientCell(p)}</td>
                <td>${escapeHtml(p.ticketType)}</td>
                <td>${p.ticketType === 'Online' ? appointmentCell(p) : '—'}</td>
                <td>${statusLabel(p)}</td>
                <td>${queueActions(p)}</td>
            </tr>`).join('');
    } catch (err) {
        console.error(err);
        body.innerHTML = `<tr><td colspan="7" class="queue-empty" style="color:#c0392b;">Could not reach the server.</td></tr>`;
    }
}

function clearQueueSearch() {
    lastQueueSearch = '';
    lastSearchResults = [];
    const input = document.getElementById('queueSearchInput');
    if (input) input.value = '';
    const wrap = document.getElementById('queueSearchResults');
    if (wrap) wrap.style.display = 'none';
    const clearBtn = document.getElementById('queueSearchClear');
    if (clearBtn) clearBtn.style.display = 'none';
}

(function wireQueueSearch() {
    const form = document.getElementById('queueSearchForm');
    if (!form) return;
    form.addEventListener('submit', e => {
        e.preventDefault();
        const term = document.getElementById('queueSearchInput').value.trim();
        if (term.length < 2) { alert('Type at least 2 letters of the name or ticket number.'); return; }
        runQueueSearch(term);
    });
    const clearBtn = document.getElementById('queueSearchClear');
    if (clearBtn) clearBtn.addEventListener('click', clearQueueSearch);
})();

// Reprint a ticket for a patient who lost theirs. Looks in the search
// results first, then in the queue currently on screen.
async function reprintTicket(queueNum, date) {
    let p = null;
    try { p = await findTicket(queueNum, date); } catch (err) { console.error(err); }
    if (!p) { alert('Ticket not found.'); return; }
    if (p.ticketType === 'Online') {
        printQueueTicket(p.queueNum, 'Online', {
            date: formatLongDate(p.preferredDate || ticketDate(p)),
            time: formatTime(p.scheduledTime),
            confirmed: p.status !== 'PENDING'
        });
    } else {
        printQueueTicket(p.queueNum, 'Walk-in');
    }
}

// --- MULTI-WINDOW SYNCHRONIZATION ---
// Same-browser tabs refresh immediately; other PCs pick changes up from
// the regular polling below.
window.addEventListener('storage', (e) => {
    if (e.key === 'quickmend_data_by_date' || e.key === 'quickmend_new_patient_trigger') {
        updateQueueUI();
        updateDashboardStats();
    }
});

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

    // Print physical slip. Walk-ins are first come, first served (Senior
    // Citizen / PWD / Pregnant first) and fill the gaps between online
    // appointments, so the slip shows how many are ahead right now.
    const aheadText = typeof ticket.ahead === 'number'
        ? (ticket.ahead === 0 ? 'You are next in line.' : `Patients ahead of you: ${ticket.ahead}`)
        : null;
    printQueueTicket(ticket.queueNum, "Walk-in", null, aheadText);

    alert("Walk-in Registered: " + ticket.queueNum + (aheadText ? ". " + aheadText : "") + " Printing slip...");
    form.reset();
    showWelcome();
});

document.getElementById('onlineRegistrationForm').addEventListener('submit', async function (e) {
    e.preventDefault();
    const form = this;
    const val = id => document.getElementById(id).value.trim();
    const preferredDate = document.getElementById('onlineDate').value;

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
        preferredDate: preferredDate || null
    });
    if (!ticket) return;

    await updateDashboardStats();
    await updateQueueUI();

    document.getElementById('displayQueueNumber').innerText = ticket.queueNum;
    latestAppointmentRequest = {
        date: formatLongDate(preferredDate)
    };
    document.getElementById('displayAppointment').innerText =
        'Requested date: ' + latestAppointmentRequest.date +
        '. The receptionist will call you to set your appointment time.';
    document.getElementById('queueModal').style.display = 'flex';
    form.reset();
});

// --- DATE VISITATION LOGIC ---
function changeDashboardDate(newDate) {
    if (!newDate) newDate = getTodayString(); // date box was cleared -> go back to today
    currentViewingDate = newDate;
    const rangeStart = new Date(`${appointmentOverviewStartDate}T00:00:00`);
    const rangeEnd = new Date(rangeStart);
    rangeEnd.setDate(rangeEnd.getDate() + 7);
    const selected = new Date(`${newDate}T00:00:00`);
    if (selected < rangeStart || selected >= rangeEnd) {
        appointmentOverviewStartDate = newDate;
        appointmentOverviewLastRefresh = 0;
    }
    const filters = ['recordsDateFilter', 'dashboardDateFilter', 'queueDateFilter'];
    filters.forEach(id => {
        const el = document.getElementById(id);
        if (el) el.value = newDate;
    });
    updateTableUI();
    updateSummaryTableUI();
    updateQueueUI();
    renderAppointmentDaysFromCurrentSelection();
}

function renderAppointmentDaysFromCurrentSelection() {
    const selectedButton = document.querySelector('.appointment-day-card.selected');
    if (selectedButton) {
        selectedButton.classList.remove('selected');
        selectedButton.setAttribute('aria-pressed', 'false');
    }
    const nextButton = Array.from(document.querySelectorAll('.appointment-day-card'))
        .find(button => button.dataset.appointmentDate === currentViewingDate);
    if (nextButton) {
        nextButton.classList.add('selected');
        nextButton.setAttribute('aria-pressed', 'true');
    }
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
        const avgEl = document.getElementById('count-avgwait');
        if (avgEl) avgEl.innerText = stats.avgWaitMinutes == null ? '--' : `${stats.avgWaitMinutes} min`;
        const avgNote = document.getElementById('count-avgwait-note');
        if (avgNote) avgNote.innerText = stats.servedCount
            ? `${stats.servedCount} walk-in${stats.servedCount === 1 ? '' : 's'} served today`
            : 'No walk-ins served yet today';
        const confirmEl = document.getElementById('count-toconfirm');
        if (confirmEl) confirmEl.innerText = stats.awaitingConfirmation
            ? `${stats.awaitingConfirmation} online request${stats.awaitingConfirmation === 1 ? '' : 's'} to confirm`
            : '';
        const breakdown = document.getElementById('count-breakdown');
        if (breakdown && stats.walkIn && stats.online) {
            const parts = [`${stats.walkIn.waiting + stats.walkIn.served} walk-in`,
                `${stats.online.arrived + stats.online.served} online arrived`];
            if (stats.noShow) parts.push(`${stats.noShow} no-show`);
            if (stats.cancelled) parts.push(`${stats.cancelled} cancelled`);
            breakdown.innerText = parts.join(' · ');
        }
        setText('laneWalkInServing', stats.walkIn ? stats.walkIn.nowServing : '--');
        setText('laneOnlineServing', stats.online ? stats.online.nowServing : '--');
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
// queueAction('call') now marks a ticket SERVED directly in the database and
// refreshes stats itself, so this no longer needs to track a local counter.
function completePatientConsultation() { updateDashboardStats(); }

// MYSQL INTEGRATION: since the queue now lives in MySQL instead of this
// browser's localStorage, a second PC/terminal needs to poll for changes
// to stay in sync (the old same-browser-only 'storage' event can't see
// changes made on a different machine). Every 5s is frequent enough for a
// clinic queue without hammering the server.
let queuePollInProgress = false;
setInterval(async () => {
    const scheduleDialog = document.getElementById('scheduleDialog');
    if (queuePollInProgress || (scheduleDialog && scheduleDialog.open)) return;

    queuePollInProgress = true;
    try {
        await Promise.all([updateQueueUI(), updateDashboardStats()]);
        // Keep Patient Records fresh so newly registered patients appear
        // without a manual refresh (only for roles allowed to see records).
        const recordsTab = document.getElementById('tab-records');
        if (currentUser && ['Admin', 'Nurse', 'Doctor'].includes(currentUser.role) &&
            recordsTab && recordsTab.style.display !== 'none') {
            await updateTableUI();
        }
    } finally {
        queuePollInProgress = false;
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