// --- GLOBAL DATA STORAGE ---
// Patient records live in MySQL; this is only an in-memory cache of the
// days being viewed. Older versions kept a copy in localStorage, which left
// patient details on shared reception PCs - remove any leftover copy.
try { localStorage.removeItem('quickmend_data_by_date'); } catch (err) { /* storage unavailable */ }
let patientFormDataByDate = {};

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
        notify("You were signed out: your sign-in ended after a shift (12 hours), or the password was changed or the account turned off. Please sign in again.", 'error');
        showAdminLogin();
    }
    return res;
};

// Prevents a double click / double tap from sending the same request twice
// (e.g. two tickets, or calling two patients). The button is disabled and
// shows `busyText` until the action finishes.
async function withBusy(button, busyText, action) {
    if (button && button.dataset.busy === '1') return;
    const label = button ? button.innerHTML : '';
    if (button) {
        button.dataset.busy = '1';
        button.disabled = true;
        button.setAttribute('aria-busy', 'true');
        if (busyText) button.textContent = busyText;
    }
    try { return await action(); }
    finally {
        if (button) {
            button.dataset.busy = '';
            button.disabled = false;
            button.removeAttribute('aria-busy');
            button.innerHTML = label;
        }
    }
}

// Writes a table body only when its content actually changed, so the
// 5-second refresh does not wipe keyboard focus or move rows under the
// pointer when nothing is different.
function setRows(tbody, html) {
    if (!tbody || tbody.dataset.rendered === html) return;
    const focusedId = document.activeElement && tbody.contains(document.activeElement)
        ? document.activeElement.dataset.focusKey : null;
    tbody.innerHTML = html;
    tbody.dataset.rendered = html;
    if (focusedId) {
        const again = tbody.querySelector(`[data-focus-key="${CSS.escape(focusedId)}"]`);
        if (again) again.focus();
    }
}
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

// Patient data is never written to browser storage (shared clinic PCs).
function persistData() { }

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
    totalPatients = 0; // in-memory only; nothing is stored in the browser
    pendingQueue = 0;

    updateDashboardStats();
    updateQueueUI();
    updateTableUI();
}

// --- THERMAL PRINTER LOGIC ---
// The QuickMend Kiosk desktop app (WebView2) exposes chrome.webview; it
// prints slips silently and reports back if the printer failed.
const kioskHost = (window.chrome && window.chrome.webview) || null;
if (kioskHost) {
    kioskHost.addEventListener('message', e => {
        const m = e.data;
        if (m && m.type === 'printResult' && !m.ok) {
            notify('Your number could not be printed. Please show this screen to the receptionist.', 'error');
        }
    });
}

// appointment: { date, time?, confirmed? } for online tickets.
// note: extra line under the number (e.g. "Patients ahead of you: 3").
// issuedAt: the ticket's server createdAt, so the slip (and any reprint)
// shows when it was actually issued rather than the kiosk PC's clock.
//
// Kiosk setup (see README "Kiosk ticket printer"): 58 mm thermal printer
// (OC-58IIH) with its vendor driver, paper size set to 58 mm roll, set as the
// Windows default printer, and the browser started with --kiosk-printing so
// tickets print without a dialog.
function printQueueTicket(queueNumber, type, appointment = null, note = null, issuedAt = null) {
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
                    /* 58mm thermal roll (OC-58IIH), ~48mm printable width */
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
                    ${escapeHtml(formatTicketStamp(issuedAt))}
                </div>
            </body>
        </html>
    `;

    // Inside the QuickMend Kiosk app the app prints the slip itself, straight
    // to the ticket printer with no dialog. In a normal browser it falls back
    // to the browser's print dialog.
    if (kioskHost) {
        kioskHost.postMessage({ type: 'printTicket', html: receiptHtml });
        return;
    }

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

// Ticket date/time in clinic (Asia/Manila) time. The server stores
// createdAt as Manila wall-clock time without an offset, so its digits are
// used as-is; parsing it with new Date() would shift it on a kiosk PC set to
// another timezone. Without a server time, "now" is shown in Manila time.
function formatTicketStamp(issuedAt) {
    const pad = n => String(n).padStart(2, '0');
    const m = typeof issuedAt === 'string' && issuedAt.match(/^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/);
    if (m) {
        const h = Number(m[4]);
        return `${m[2]}/${m[3]}/${m[1]} ${pad(h % 12 || 12)}:${m[5]} ${h < 12 ? 'AM' : 'PM'}`;
    }
    return new Date().toLocaleString('en-US', {
        timeZone: 'Asia/Manila', month: '2-digit', day: '2-digit', year: 'numeric',
        hour: '2-digit', minute: '2-digit'
    }).replace(',', '');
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

// The patient's first screen is the choice itself (no extra "Enter" step).
function showWelcome() { showChoices(); }
function showChoices() {
    hideAll();
    document.getElementById('portalWrapper').style.display = 'flex';
    document.getElementById('choiceState').style.display = 'block';
    applyKioskUI();
}

// Walk-in tickets prove the patient is at the clinic, so they are only taken
// in the clinic's QuickMend Kiosk app. The app has no login: it identifies
// itself to the server with a kiosk device key it adds to every API request.
// The hosted website offers online appointments only; the walk-in choice is
// never shown in a normal browser.
// Kiosk mode = inside the kiosk app (or a browser signed in with a Kiosk
// account): patient screens only, auto-reset, no dashboard, no idle lock.
function isKiosk() { return !!kioskHost || (!!currentUser && currentUser.role === 'Kiosk'); }

function applyKioskUI() {
    document.body.classList.toggle('kiosk-mode', isKiosk());
    // Walk-in registration lives only in the QuickMend Kiosk app; the hosted
    // website (any browser, any account) offers online appointments only.
    const canWalkIn = !!kioskHost;
    const walkIn = document.getElementById('walkInChoice');
    if (walkIn) walkIn.hidden = !canWalkIn;
    const note = document.getElementById('walkInKioskNote');
    if (note) note.hidden = canWalkIn;
    // The kiosk app has no sign-in at all and is turned off by closing it,
    // so neither "Staff sign-in" nor "Turn off" is shown there.
    const exit = document.getElementById('kioskExit');
    if (exit) exit.hidden = !isKiosk() || !!kioskHost;
    const staffLink = document.getElementById('staffAccess');
    if (staffLink) staffLink.hidden = isKiosk();
}

// The kiosk app is the registration screen only. Staff sign in on the
// QuickMend website; a session that somehow exists in the app is ended.
const KIOSK_APP_ONLY_MESSAGE = 'Staff sign-in is not available on the registration kiosk. Use the QuickMend website.';
function isWrongAccountForKioskApp(user) { return !!kioskHost && !!user; }

function showWalkInForm() {
    if (!kioskHost) { showChoices(); return; }
    hideAll();
    document.getElementById('portalWrapper').style.display = 'flex';
    document.getElementById('walkInFormState').style.display = 'block';
    document.getElementById('walkInLastName').focus({ preventScroll: true });
}

async function exitKioskMode() {
    const ok = await askConfirm({
        title: 'Turn off kiosk mode?',
        message: 'Patients will not be able to take walk-in tickets on this device until a staff member signs the kiosk in again.',
        confirmLabel: 'Turn off kiosk',
        danger: true
    });
    if (!ok) return;
    await logout();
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
// everything; nav-overview isn't listed because every
// logged-in role can see those.
const ROLE_NAV = {
    // The Live monitor shortcut is for whoever sets up the waiting-room TV.
    Receptionist: ['nav-queue', 'nav-display'],
    // Nurse/Doctor get a read-only view of the queue (the "nurse's panel").
    Nurse: ['nav-mypatients', 'nav-queue', 'nav-forms', 'nav-records', 'nav-medicines', 'nav-prenatal', 'nav-immunization', 'nav-ncd', 'nav-referrals', 'nav-summary'],
    Doctor: ['nav-mypatients', 'nav-queue', 'nav-forms', 'nav-records', 'nav-medicines', 'nav-prenatal', 'nav-immunization', 'nav-ncd', 'nav-referrals', 'nav-summary'],
    Admin: ['nav-queue', 'nav-forms', 'nav-records', 'nav-medicines', 'nav-prenatal', 'nav-immunization', 'nav-ncd', 'nav-referrals', 'nav-summary', 'nav-manageusers', 'nav-display']
};
const ALL_GATED_NAV = ['nav-mypatients', 'nav-medicines', 'nav-prenatal', 'nav-immunization', 'nav-ncd', 'nav-referrals', 'nav-queue', 'nav-forms', 'nav-records', 'nav-summary', 'nav-manageusers', 'nav-display'];

function applyRoleVisibility(role) {
    const allowed = ROLE_NAV[role] || [];
    ALL_GATED_NAV.forEach(id => {
        const el = document.getElementById(id);
        if (el) el.style.display = allowed.includes(id) ? '' : 'none';
    });
    // Nurse: intake and the case / pedia / child health records. The
    // medical examination and the diagnosis are the doctor's (the server
    // enforces the same rule).
    const nurse = role === 'Nurse';
    const navExam = document.getElementById('nav-checkup');
    if (navExam) navExam.style.display = nurse ? 'none' : '';
    document.querySelectorAll('.profile-form-link[onclick*="checkup"]').forEach(link => { link.style.display = nurse ? 'none' : ''; });
    const diagnosis = document.getElementById('viewDiagnosis');
    if (diagnosis) {
        diagnosis.readOnly = nurse;
        diagnosis.classList.toggle('is-doctor-only', nurse);
        let note = document.getElementById('viewDiagnosisNote');
        if (!note) {
            note = document.createElement('p');
            note.id = 'viewDiagnosisNote';
            note.className = 'field-help';
            note.textContent = 'Only the doctor can write the diagnosis and recommendations.';
            diagnosis.insertAdjacentElement('afterend', note);
        }
        note.hidden = !nurse;
        diagnosis.setAttribute('aria-describedby', 'viewDiagnosisNote');
    }
}

function showDashboard() {
    // The kiosk account has no dashboard: it is the patient screen.
    // Inside the kiosk app nobody gets a dashboard.
    if (isKiosk() || kioskHost) { showChoices(); return; }
    hideAll();
    setText('dashHeaderDate', new Date().toLocaleDateString('en-PH', { weekday: 'long', month: 'long', day: 'numeric', year: 'numeric', timeZone: 'Asia/Manila' }));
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
    const landingTab = !currentUser ? 'overview'
        : ['Doctor', 'Nurse'].includes(currentUser.role) ? 'mypatients'
        : currentUser.role === 'Receptionist' ? 'queue' : 'overview';
    switchTab(landingTab);
    resetIdleTimer();
}

async function logout() {
    try { await fetch('/api/auth/logout', { method: 'POST' }); } catch (err) { console.error(err); }
    currentUser = null;
    showWelcome();
}

// --- Idle screen lock (staff) ---
// Sessions do not expire, so an unattended reception PC locks itself after
// 15 minutes without input. Unlocking needs the same account's password;
// "Sign out" ends the session. The kiosk account never locks.
const IDLE_LOCK_MS = 15 * 60 * 1000;
let idleTimer = null;
let screenLocked = false;

function resetIdleTimer() {
    clearTimeout(idleTimer);
    if (!currentUser || isKiosk() || screenLocked) return;
    idleTimer = setTimeout(lockScreen, IDLE_LOCK_MS);
}
['pointerdown', 'keydown', 'wheel', 'touchstart'].forEach(evt =>
    document.addEventListener(evt, () => { if (!screenLocked) resetIdleTimer(); resetKioskTimer(); }, { passive: true, capture: true }));

// On the shared kiosk, a half-filled form (or a ticket left on screen) is
// cleared after 2 minutes without a touch, so the next patient never sees
// the previous patient's details.
const KIOSK_RESET_MS = 2 * 60 * 1000;
let kioskTimer = null;
function resetKioskTimer() {
    clearTimeout(kioskTimer);
    if (!isKiosk()) return;
    kioskTimer = setTimeout(() => {
        if (!isKiosk()) return;
        ['registrationForm', 'onlineRegistrationForm'].forEach(id => { const f = document.getElementById(id); if (f) f.reset(); });
        ['walkInAge', 'onlineAge'].forEach(id => { const f = document.getElementById(id); if (f) f.value = ''; });
        document.querySelectorAll('dialog[open]').forEach(d => d.close());
        showChoices();
    }, KIOSK_RESET_MS);
}

async function lockScreen() {
    if (!currentUser || isKiosk() || screenLocked) return;
    screenLocked = true;
    document.body.classList.add('screen-locked');
    const username = currentUser.username;
    try {
        while (currentUser) {
            const result = await askConfirm({
                title: 'Screen locked',
                message: `This screen locked after 15 minutes without use. Enter the password for ${username} to continue.`,
                input: { label: 'Password', type: 'password', autocomplete: 'current-password', minLength: 1, tooShort: 'Enter the password.' },
                confirmLabel: 'Unlock',
                cancelLabel: 'Sign out'
            });
            if (!result) { await logout(); return; }
            const res = await fetch('/api/auth/login', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ username, password: result.value })
            }).catch(() => null);
            if (res && res.ok) { currentUser = await res.json(); return; }
            const data = res ? await res.json().catch(() => ({})) : {};
            notify(res ? (data.error || 'Wrong password.') : 'Could not reach the server.', 'error');
        }
    } finally {
        screenLocked = false;
        document.body.classList.remove('screen-locked');
        resetIdleTimer();
    }
}

// Checks for an existing login cookie on page load, so a refresh doesn't
// force staff to log in again every time.
async function checkExistingSession() {
    try {
        const res = await fetch('/api/auth/me');
        if (res.status === 204 || !res.ok) { applyKioskUI(); return; }
        const user = await res.json();
        if (isWrongAccountForKioskApp(user)) {
            await fetch('/api/auth/logout', { method: 'POST' }).catch(() => {});
            showChoices();
            return;
        }
        currentUser = user;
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
            tbody.innerHTML = `<tr><td colspan="6" style="text-align:center; padding:20px; color:var(--ink-3); font-style:italic;">No accounts yet.</td></tr>`;
            return;
        }
        tbody.innerHTML = users.map(u => `
            <tr>
                <td>${escapeHtml(u.username)}</td>
                <td>${escapeHtml(u.fullName || '')}</td>
                <td>${escapeHtml(u.role)}</td>
                <td>${isClinicianRole(u.role)
                    ? (u.assignedRoom ? `${escapeHtml(u.assignedRoom)} · ${u.onDuty ? '<span style="color:var(--success); font-weight:bold;">In</span>' : '<span style="color:var(--ink-3);">Out</span>'}` : '<span style="color:var(--danger);">Not assigned</span>')
                    : '<span style="color:var(--ink-3);">-</span>'}</td>
                <td>${u.isActive ? '<span style="color:var(--success); font-weight:bold;">Active</span>' : '<span style="color:var(--danger);">Deactivated</span>'}</td>
                <td>
                    ${isClinicianRole(u.role) ? `<button type="button" class="user-action-btn reset" onclick="changeUserRoom(${u.id})">Change Room</button>
                    <button type="button" class="user-action-btn reset" onclick="showDutyFor(${u.id})">Time in records</button>` : ''}
                    <button type="button" class="user-action-btn reset" onclick="resetUserPassword(${u.id})">Reset Password</button>
                    ${u.isActive
                ? `<button type="button" class="user-action-btn toggle" onclick="deactivateUser(${u.id})">Deactivate</button>`
                : `<button type="button" class="user-action-btn activate" onclick="activateUser(${u.id})">Activate</button>`}
                    <button type="button" class="user-action-btn remove" onclick="removeUser(${u.id})">Remove</button>
                </td>
            </tr>`).join('');
    } catch (err) {
        console.error(err);
        tbody.innerHTML = `<tr><td colspan="6" style="text-align:center; padding:20px; color:var(--danger);">Could not reach the server.</td></tr>`;
    }
    await loadRoomOptions();
    syncDutyUserOptions();
}

// --- Room assignment (Admin) ---
// Each doctor/nurse account has one room. They see and manage only that
// room; a nurse assisting a doctor gets the doctor's room.
function isClinicianRole(role) { return role === 'Doctor' || role === 'Nurse'; }
let roomNamesCache = [];

async function loadRoomOptions() {
    try {
        const res = await fetch('/api/auth/rooms');
        if (!res.ok) return;
        roomNamesCache = await res.json();
        const list = document.getElementById('roomOptions');
        if (list) list.innerHTML = roomNamesCache.map(r => `<option value="${escapeHtml(r)}"></option>`).join('');
    } catch (err) { console.error(err); }
}

function syncNewUserRoomField() {
    const role = document.getElementById('newUserRole');
    const field = document.getElementById('newUserRoomField');
    const input = document.getElementById('newUserRoom');
    if (!role || !field || !input) return;
    const show = isClinicianRole(role.value);
    field.hidden = !show;
    input.required = show;
}
document.addEventListener('DOMContentLoaded', () => {
    const role = document.getElementById('newUserRole');
    if (role) { role.addEventListener('change', syncNewUserRoomField); syncNewUserRoomField(); }
});

async function changeUserRoom(id) {
    const user = findStaffUser(id);
    if (!user) return;
    const result = await askConfirm({
        title: `Room for ${user.username}`,
        message: `${user.role}s see and manage only their own room. To have a nurse assist a doctor, give them the same room.`,
        input: { label: 'Room', value: user.assignedRoom || '', maxLength: 30, suggestions: roomNamesCache, minLength: 1,
                 help: 'Pick an existing room or type a new name (for example Room 3).',
                 tooShort: 'Enter a room name.' },
        confirmLabel: 'Save room'
    });
    if (!result) return;
    const room = result.value.trim();
    if (await callUserApi(`/api/auth/users/${id}/room`, 'POST', { room })) {
        notify(`${user.username} is now assigned to ${room}.`, 'success');
        await loadUsersList();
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
            notify(data.error || "That did not work. Please try again.", 'error');
            return false;
        }
        return true;
    } catch (err) {
        console.error(err);
        notify("Could not reach the server. Nothing was changed.", 'error');
        return false;
    }
}

function findStaffUser(id) { return staffUsersCache.find(u => u.id === id); }

const PASSWORD_MIN = 10; // same as AuthApiController.MinPasswordLength

async function resetUserPassword(id) {
    const user = findStaffUser(id);
    if (!user) return;
    const result = await askConfirm({
        title: `New password for ${user.username}`,
        message: 'Anyone signed in with this account is signed out as soon as the password changes.',
        input: { label: 'New password', type: 'password', autocomplete: 'new-password', minLength: PASSWORD_MIN,
                 help: `At least ${PASSWORD_MIN} characters. Letters, numbers, spaces and symbols are all allowed.`,
                 tooShort: `The password must be at least ${PASSWORD_MIN} characters.` },
        confirmLabel: 'Change password'
    });
    if (!result) return;
    if (await callUserApi(`/api/auth/users/${id}/reset-password`, 'POST', { newPassword: result.value })) {
        notify(`Password changed for ${user.username}. Give them the new password in person.`, 'success');
    }
}

async function deactivateUser(id) {
    const user = findStaffUser(id);
    if (!user) return;
    const ok = await askConfirm({
        title: `Turn off ${user.username}?`,
        message: 'They are signed out right away and cannot sign in until you turn the account back on. Their history is kept.',
        confirmLabel: 'Turn off account',
        danger: true
    });
    if (ok && await callUserApi(`/api/auth/users/${id}/deactivate`, 'POST')) await loadUsersList();
}

async function activateUser(id) {
    if (await callUserApi(`/api/auth/users/${id}/activate`, 'POST')) await loadUsersList();
}

async function removeUser(id) {
    const user = findStaffUser(id);
    if (!user) return;
    const ok = await askConfirm({
        title: `Remove ${user.username} permanently?`,
        message: 'The account is deleted and cannot be restored. To stop someone signing in but keep the account, turn it off instead.',
        confirmLabel: 'Remove account',
        danger: true
    });
    if (ok && await callUserApi(`/api/auth/users/${id}`, 'DELETE')) await loadUsersList();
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
            const assignedRoom = isClinicianRole(role) ? document.getElementById('newUserRoom').value.trim() : null;
            if (isClinicianRole(role) && !assignedRoom) {
                notify('Choose the room this doctor or nurse works in (for example Room 1).', 'error');
                document.getElementById('newUserRoom').focus();
                return;
            }
            if (password.length < PASSWORD_MIN) {
                notify(`The password must be at least ${PASSWORD_MIN} characters.`, 'error');
                document.getElementById('newUserPassword').focus();
                return;
            }
            await withBusy(createUserForm.querySelector('button[type="submit"]'), 'Adding…', async () => {
                try {
                    const res = await fetch('/api/auth/users', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({ username, fullName, password, role, assignedRoom })
                    });
                    const data = await res.json().catch(() => ({}));
                    if (!res.ok) { notify(data.error || "Could not create the account.", 'error'); return; }
                    createUserForm.reset();
                    syncNewUserRoomField();
                    notify(`Account ${username} (${role}${assignedRoom ? ', ' + assignedRoom : ''}) created.`, 'success');
                    await loadUsersList();
                } catch (err) {
                    console.error(err);
                    notify("Could not reach the server. The account was not created.", 'error');
                }
            });
        });
    }
});

// The menu may scroll up/down, never sideways (focus could shift it left and
// cut the labels off while the sidebar is narrow).
document.addEventListener('DOMContentLoaded', () => {
    const menu = document.querySelector('.sidebar-menu');
    if (menu) menu.addEventListener('scroll', () => { if (menu.scrollLeft) menu.scrollLeft = 0; });
});

function toggleSubmenu() {
    const submenu = document.getElementById('submenu-patient');
    const open = submenu.style.display === 'none';
    submenu.style.display = open ? 'block' : 'none';
    const toggle = document.getElementById('nav-forms');
    if (toggle) toggle.setAttribute('aria-expanded', String(open));
}

function switchTab(tabId) {
    linkedRecordId = null; // set again by switchTabFromProfile when opening a form from a profile
    if (tabId === 'checkup') { // never show the previous patient's data
        const examForm = document.getElementById('checkupForm');
        if (examForm) examForm.reset();
        examPrefilledName = '';
    }
    if (tabId !== 'single-record') profileReturnTab = 'records';
    const sections = ['overview', 'mypatients', 'medicines', 'prenatal', 'immunization', 'ncd', 'referrals', 'forms', 'pedia', 'childhealth', 'checkup', 'records', 'single-record', 'queue', 'summary', 'manageusers'];

    sections.forEach(s => {
        const el = document.getElementById('tab-' + s) || document.getElementById(s + '-section') || document.getElementById(s);
        if (el) el.style.display = 'none';
    });

    document.querySelectorAll('.menu-item').forEach(m => { m.classList.remove('active'); m.removeAttribute('aria-current'); });
    requestAnimationFrame(() => document.querySelectorAll('.menu-item.active').forEach(m => m.setAttribute('aria-current', 'page')));
    const title = document.getElementById('dashHeaderTitle');

    if (tabId === 'queue') {
        const queueTab = document.getElementById('tab-queue');
        if (queueTab) {
            queueTab.style.display = 'block';
            title.innerText = "Queue";
            const navQueue = document.getElementById('nav-queue');
            if (navQueue) navQueue.classList.add('active');
            updateQueueUI();
        }
    } else if (tabId === 'mypatients') {
        document.getElementById('tab-mypatients').style.display = 'block';
        title.innerText = "My patients";
        document.getElementById('nav-mypatients').classList.add('active');
        loadMyPatients();
    } else if (tabId === 'referrals') {
        document.getElementById('tab-referrals').style.display = 'block';
        title.innerText = "Referrals";
        document.getElementById('nav-referrals').classList.add('active');
        rfCloseNew();
        rfCloseDetail();
        loadReferrals();
    } else if (tabId === 'ncd') {
        document.getElementById('tab-ncd').style.display = 'block';
        title.innerText = "NCD monitoring";
        document.getElementById('nav-ncd').classList.add('active');
        ncClose();
        loadNcdRegistry();
    } else if (tabId === 'immunization') {
        document.getElementById('tab-immunization').style.display = 'block';
        title.innerText = "Immunization & growth";
        document.getElementById('nav-immunization').classList.add('active');
        imClose();
        document.getElementById('imVaxFormWrap').innerHTML = '';
        loadImmunizationTab();
    } else if (tabId === 'prenatal') {
        document.getElementById('tab-prenatal').style.display = 'block';
        title.innerText = "Prenatal care";
        document.getElementById('nav-prenatal').classList.add('active');
        pnClose();
        loadPrenatalRegistry();
    } else if (tabId === 'medicines') {
        document.getElementById('tab-medicines').style.display = 'block';
        title.innerText = "Medicines";
        document.getElementById('nav-medicines').classList.add('active');
        closeMedicine();
        toggleAddMedicine(false);
        loadMedicines();
    } else if (tabId === 'overview') {
        document.getElementById('tab-overview').style.display = 'block';
        title.innerText = "Today";
        document.getElementById('nav-overview').classList.add('active');
    } else if (tabId === 'forms') {
        document.getElementById('tab-forms').style.display = 'block';
        title.innerText = "Case investigation form";
        document.getElementById('nav-case').classList.add('active');
    } else if (tabId === 'pedia') {
        document.getElementById('tab-pedia').style.display = 'block';
        title.innerText = "Pedia clinic record";
        document.getElementById('nav-pedia').classList.add('active');
    } else if (tabId === 'childhealth') {
        document.getElementById('tab-childhealth').style.display = 'block';
        title.innerText = "Child health record";
        document.getElementById('nav-childhealth').classList.add('active');
    } else if (tabId === 'checkup') {
        const checkupSec = document.getElementById('checkup-section');
        if (checkupSec) checkupSec.style.display = 'block';
        title.innerText = "Medical examination form";
        const navCheckup = document.getElementById('nav-checkup');
        if (navCheckup) navCheckup.classList.add('active');
    } else if (tabId === 'records') {
        document.getElementById('tab-records').style.display = 'block';
        title.innerText = "Patient records";
        document.getElementById('nav-records').classList.add('active');
        updateTableUI();
    } else if (tabId === 'summary') {
        const summaryTab = document.getElementById('tab-summary');
        if (summaryTab) {
            summaryTab.style.display = 'block';
            title.innerText = "Forms summary";
            updateSummaryTableUI();
        }
    } else if (tabId === 'single-record') {
        document.getElementById('tab-single-record').style.display = 'block';
        document.getElementById('nav-pedia').classList.add('active');
    } else if (tabId === 'manageusers') {
        const usersTab = document.getElementById('tab-manageusers');
        if (usersTab) {
            usersTab.style.display = 'block';
            title.innerText = "Staff accounts";
            const navUsers = document.getElementById('nav-manageusers');
            if (navUsers) navUsers.classList.add('active');
            loadUsersList();
            if (!document.getElementById('dutyFrom').value) setDutyRange('today');
            else loadDutyLog();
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
    PENDING: 'To confirm',
    CONFIRMED: 'Booked',
    WAITING: 'In line',
    SERVED: 'Called',
    NO_SHOW: 'No-show',
    CANCELLED: 'Cancelled',
    DECLINED: 'Declined'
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
        return '<span class="q-unset">Not set yet</span>'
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
        + (phone ? `<small class="q-sub"><a href="tel:${escapeAttr(tel)}">${escapeHtml(phone)}</a></small>` : '')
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
    return `<button type="button" class="btn q-btn ${cls}" title="${escapeHtml(title || '')}"
        data-focus-key="${escapeHtml(op + ':' + p.queueNum)}"
        onclick="queueAction('${escapeAttr(op)}', '${escapeAttr(p.queueNum)}', '${escapeAttr(ticketDate(p))}', this)">${label}</button>`;
}

// Senior Citizen / PWD / Pregnant is a claim until staff have seen the ID
// or the patient; only verified claims move a patient up the line.
function needsPriorityCheck(p) {
    return p.priorityClaimed && !p.priorityVerified && ['PENDING', 'CONFIRMED', 'WAITING'].includes(p.status);
}

function reprintBtn(p) {
    return `<button type="button" class="btn q-btn q-btn-outline" title="Print this ticket again"
        onclick="reprintTicket('${escapeAttr(p.queueNum)}', '${escapeAttr(ticketDate(p))}')">Reprint</button>`;
}

// The buttons a ticket gets depend on its status (same rules the server enforces).
function queueActions(p) {
    if (!canControlQueue()) return '<span class="q-viewonly">View only</span>';
    const isToday = ticketDate(p) === getTodayString();
    const b = [];
    const more = [];
    if (needsPriorityCheck(p)) {
        b.push(qBtn('Verify ID', 'q-btn-green', 'verify-priority', p, `Seen the ${p.patientCategory} ID or the patient: priority applies`));
        b.push(qBtn('Not eligible', 'q-btn-outline', 'reject-priority', p, 'Could not verify: keep in line as Regular'));
    }
    switch (p.status) {
        case 'PENDING':
            b.push(scheduleBtn('Set time &amp; confirm', 'q-btn-green', 'confirm', p, 'Call the patient, agree on a time, then confirm'));
            more.push(qBtn('Decline', 'q-btn-danger', 'decline', p, 'Invalid or duplicate request, or the date is not possible'));
            break;
        case 'CONFIRMED':
            if (isToday) b.push(qBtn('Check in', 'q-btn-green', 'checkin', p, 'Patient has arrived - put them in the online lane'));
            b.push(scheduleBtn('Change time', 'q-btn-outline', 'reschedule', p, 'Give the patient a different appointment time'));
            more.push(qBtn('No-show', 'q-btn-danger', 'noshow', p, 'Patient did not come'));
            more.push(qBtn('Cancel visit', 'q-btn-danger', 'cancel', p, 'Patient cancelled'));
            break;
        case 'WAITING':
            b.push(qBtn('Call now', 'q-btn-outline', 'call', p, 'Call this patient now (out of the suggested order)'));
            more.push(qBtn('No-show', 'q-btn-danger', 'noshow', p, 'Patient did not answer when called'));
            more.push(qBtn('Cancel visit', 'q-btn-danger', 'cancel', p, 'Patient left / cancelled'));
            break;
        case 'NO_SHOW':
        case 'CANCELLED':
            if (isToday) b.push(qBtn('Put back in line', 'q-btn-outline', 'restore', p, 'Patient is here now - put them back in line'));
            break;
    }
    if (['PENDING', 'CONFIRMED', 'WAITING'].includes(p.status)) more.push(reprintBtn(p));
    const menu = more.length
        ? `<details class="q-more"><summary class="btn q-btn q-btn-quiet">More<span class="visually-hidden"> actions for ${escapeHtml(p.queueNum)}</span></summary><div class="q-more-menu">${more.join('')}</div></details>`
        : '';
    return `<div class="q-actions">${b.join('')}${menu}</div>`;
}

function emptyRow(tbody, cols, text) {
    setRows(tbody, `<tr><td colspan="${cols}" class="queue-empty">${text}</td></tr>`);
}

function categoryCell(p) {
    if (!PRIORITY_CATEGORIES.includes(p.patientCategory)) return escapeHtml(p.patientCategory);
    return p.priorityVerified
        ? `<span class="q-priority">${escapeHtml(p.patientCategory)}<span class="q-priority-tag">Priority</span></span>`
        : `<span class="q-priority q-priority-unverified">${escapeHtml(p.patientCategory)}<span class="q-priority-tag">Check ID</span></span>`;
}

function renderWalkInRows(tbody, list) {
    if (list.length === 0) return emptyRow(tbody, 6, 'No walk-in patients in line.');
    setRows(tbody, list.map(p => `
        <tr>
            <td><strong>${escapeHtml(p.queueNum)}</strong></td>
            <td>${patientCell(p)}</td>
            <td>${categoryCell(p)}</td>
            <td>${escapeHtml(new Date(p.createdAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }))}</td>
            <td>${statusLabel(p)}</td>
            <td>${queueActions(p)}</td>
        </tr>`).join(''));
}

function renderOnlineRows(tbody, list) {
    if (list.length === 0) return emptyRow(tbody, 7, 'No online patients.');
    setRows(tbody, list.map(p => `
        <tr>
            <td><strong>${escapeHtml(p.queueNum)}</strong></td>
            <td>${patientCell(p)}</td>
            <td>${categoryCell(p)}</td>
            <td class="online-reason">${escapeHtml(p.reasonForVisit || 'Not provided')}</td>
            <td>${appointmentCell(p)}</td>
            <td>${statusLabel(p)}</td>
            <td>${queueActions(p)}</td>
        </tr>`).join(''));
}

function renderClosedRows(tbody, list) {
    if (list.length === 0) return emptyRow(tbody, 7, 'None.');
    setRows(tbody, list.map(p => `
        <tr>
            <td><strong>${escapeHtml(p.queueNum)}</strong></td>
            <td>${patientCell(p)}</td>
            <td>${escapeHtml(p.ticketType)}</td>
            <td>${statusLabel(p)}</td>
            <td>${escapeHtml(p.statusNote || '—')}</td>
            <td>${p.statusUpdatedAt ? escapeHtml(new Date(p.statusUpdatedAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })) : ''}${p.statusUpdatedBy ? ' · ' + escapeHtml(p.statusUpdatedBy) : ''}</td>
            <td>${queueActions(p)}</td>
        </tr>`).join(''));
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
    const myRoom = document.getElementById('myRoomCard');
    if (myRoom) myRoom.hidden = !isClinician();
}

// --- CONSULTATION ROOMS ---
// The doctor/nurse presses "Done, ready for next" in their room; the desk
// sees the room as ready and calls the next patient to it.
let lastRooms = [];
let roomsSeen = false;
// The room the Admin assigned to the signed-in doctor/nurse (from the server)
// and whether they are In (on duty) or Out.
let myAssignedRoom = null;
let myOnDuty = false;
function isClinician() { return !!currentUser && ['Doctor', 'Nurse'].includes(currentUser.role); }
function roomTime(ts) { return ts ? new Date(ts).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }) : ''; }

function renderRooms(rooms) {
    // Tell the desk the moment a room becomes free.
    if (roomsSeen && canControlQueue()) {
        rooms.filter(r => r.ready && r.available !== false && !(lastRooms.find(o => o.name === r.name) || {}).ready).forEach(r =>
            notify(`${r.name} is ready for the next patient${r.readyBy ? ' (' + r.readyBy + ')' : ''}.`, 'success', {
                action: { label: `Call next to ${r.name}`, run: () => callNextPatient(null, r.name) }, duration: 20000
            }));
    }
    lastRooms = rooms;
    roomsSeen = true;

    const strip = document.getElementById('roomsStrip');
    if (strip) {
        strip.hidden = rooms.length === 0;
        setRows(strip, rooms.map(r => `
            <div class="room-card ${r.available === false ? 'is-off' : r.ready ? 'is-ready' : 'is-busy'}">
                <p class="room-name">${escapeHtml(r.name)}</p>
                ${roomStaffLine(r)}
                ${r.available === false
                    ? `<p class="room-state">Out · no doctor or nurse is in<small>Patients are not sent here until someone times in.</small></p>`
                    : r.ready
                    ? `<p class="room-state">Ready${r.readySince ? ' since ' + escapeHtml(roomTime(r.readySince)) : ''}</p>
                       <button type="button" class="btn q-btn q-btn-primary" data-focus-key="room:${escapeHtml(r.name)}"
                           onclick="callNextPatient(this, '${escapeAttr(r.name)}')">Call next to ${escapeHtml(r.name)}</button>`
                    : r.current
                        ? `<p class="room-state">With <strong>${escapeHtml(r.current.queueNum)}</strong> ${escapeHtml(r.current.patientName)}<small>since ${escapeHtml(roomTime(r.current.servedAt))} · waiting for the doctor to press Done</small></p>`
                        : `<p class="room-state">Busy</p>`}
            </div>`).join(''));
    }
    renderMyRoom(rooms);
}

// Doctor/nurse: only the room the Admin assigned them. The patient they
// are attending is shown as "Assisting".
// "Dr. Santos (In) · Nurse Reyes (Out)" under the room name on the desk.
function roomStaffLine(r) {
    const staff = r.staff || [];
    if (!staff.length) return '';
    return `<p class="room-staff">${staff.map(p =>
        `<span class="${p.onDuty ? 'is-in' : 'is-out'}">${escapeHtml(p.name)} <em>${p.onDuty ? 'In' : 'Out'}</em></span>`).join(' · ')}</p>`;
}

async function setMyDuty(onDuty, button) {
    if (!onDuty) {
        const ok = await askConfirm({
            title: 'Time out?',
            message: `While you are Out, the desk cannot send new patients to ${myAssignedRoom || 'your room'} (unless someone else in the room is In).`,
            confirmLabel: 'Time out'
        });
        if (!ok) return;
    }
    await withBusy(button, 'Saving…', async () => {
        try {
            const res = await fetch('/api/auth/me/duty', {
                method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ onDuty })
            });
            const data = await res.json().catch(() => ({}));
            if (!res.ok) { notify(data.error || 'Could not update your status.', 'error'); return; }
            myOnDuty = !!data.onDuty;
            notify(myOnDuty ? `You are In. The desk can send patients to ${data.assignedRoom}.` : 'You are Out. No new patients will be sent to you.', 'success');
        } catch (err) {
            console.error(err);
            notify('Could not reach the server. Your status was not changed.', 'error');
        }
    });
    await updateQueueUI();
}

function renderMyRoom(rooms) {
    const card = document.getElementById('myRoomCard');
    const nameEl = document.getElementById('myRoomName');
    const body = document.getElementById('myRoomBody');
    if (!card || !body || !isClinician()) return;
    if (nameEl) nameEl.textContent = myAssignedRoom || '';
    if (!myAssignedRoom) {
        setRows(body, '<p class="my-room-status">No room assigned yet.</p><p class="my-room-help">Ask the Admin to assign your room under Staff accounts.</p>');
        return;
    }
    const room = rooms.find(r => r.name.toLowerCase() === myAssignedRoom.toLowerCase());
    if (!room) { setRows(body, `<p class="my-room-status">${escapeHtml(myAssignedRoom)} is not available right now.</p>`); return; }
    const duty = `<div class="my-room-duty ${myOnDuty ? 'is-in' : 'is-out'}">
            <p><strong>${myOnDuty ? 'You are In' : 'You are Out'}</strong>
               <small>${myOnDuty ? 'The desk can send patients to your room.' : 'The desk will not send new patients to you.'}</small></p>
            <button type="button" class="btn ${myOnDuty ? 'outline-btn' : 'btn-primary'}" data-focus-key="myduty"
                onclick="setMyDuty(${!myOnDuty}, this)">${myOnDuty ? 'Time out' : 'Time in'}</button>
        </div>`;
    setRows(body, duty + (room.ready
        ? `<p class="my-room-status">Ready for the next patient${room.readySince ? ' since ' + escapeHtml(roomTime(room.readySince)) : ''}.</p>
           <p class="my-room-help">The reception desk has been told. The next patient's number will show on the monitor with “${escapeHtml(room.name)}”.</p>`
        : room.current
            ? `<p class="my-room-label">Assisting</p>
               <p class="my-room-now"><span class="my-room-num">${escapeHtml(room.current.queueNum)}</span> ${escapeHtml(room.current.patientName)}
                   <small>called ${escapeHtml(roomTime(room.current.servedAt))}</small></p>
               <div class="my-room-actions">
                   <button type="button" class="btn outline-btn my-room-done" data-focus-key="myopen" onclick="switchTab('mypatients')">View patient</button>
                   <button type="button" class="btn btn-primary my-room-done" data-focus-key="mydone" onclick="markRoomDone('${escapeAttr(room.name)}', this)">Done, ready for next</button>
               </div>`
            : `<p class="my-room-status">Busy.</p>
               <button type="button" class="btn btn-primary my-room-done" data-focus-key="mydone" onclick="markRoomDone('${escapeAttr(room.name)}', this)">Ready for next patient</button>`));
}

async function markRoomDone(room, button) {
    await withBusy(button, 'Saving…', async () => {
        try {
            const res = await fetch(`${QUEUE_API}/rooms/${encodeURIComponent(room)}/done`, {
                method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}'
            });
            const data = await res.json().catch(() => ({}));
            if (!res.ok) { notify(data.error || 'Could not update the room.', 'error'); return; }
            notify(`${room} marked ready. The desk will call the next patient.`, 'success');
        } catch (err) {
            console.error(err);
            notify('Could not reach the server. The room was not updated.', 'error');
        }
    });
    await updateQueueUI();
}

// Which room a call goes to: the ready room that has waited longest; if none
// (or the clinic has several and none said ready) the receptionist chooses.
async function chooseRoomForCall(queueNum) {
    const all = lastRooms || [];
    if (all.length === 0) return '';
    // Rooms whose doctor/nurse is Out get no patients.
    const rooms = all.filter(r => r.available !== false);
    if (rooms.length === 0) {
        notify('No room has a doctor or nurse who is In right now. Ask them to press Time in.', 'error');
        return null;
    }
    if (rooms.length === 1) return rooms[0].name;
    const ready = rooms.filter(r => r.ready).sort((a, b) => String(a.readySince || '').localeCompare(String(b.readySince || '')));
    if (ready.length) return ready[0].name;
    const answer = await askConfirm({
        title: queueNum ? `Send ${queueNum} to which room?` : 'Send the next patient to which room?',
        message: 'No room has said it is ready yet. Choose the room the patient should go to.',
        reasons: rooms.map(r => r.name),
        reasonRequired: true,
        confirmLabel: 'Call patient'
    });
    if (!answer) return null;
    return rooms.find(r => r.name === answer.reason) ? answer.reason : null;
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
        renderRecentlyCalled(data.recentlyCalled || [], data.undoCallMinutes || 10);
        myAssignedRoom = data.myRoom || null;
        myOnDuty = !!data.myOnDuty;
        renderRooms(data.rooms || []);
        setQueueStale(false);
        if (canControlQueue()) updateCallNextPreview(date);
    } catch (err) {
        console.error(err);
        // Keep the last good lists on screen and say they may be out of date.
        if (!lastQueueSnapshot || lastQueueSnapshot.date !== date) {
            setRows(walkInBody, `<tr><td colspan="6" class="queue-empty queue-error">Could not load the queue. Retrying every 5 seconds.</td></tr>`);
            setRows(onlineBody, `<tr><td colspan="7" class="queue-empty queue-error">Could not load the queue. Retrying every 5 seconds.</td></tr>`);
        }
        setQueueStale(true);
    }
    updateAppointmentOverview();
}

function setQueueStale(stale) {
    const banner = document.getElementById('queueStale');
    if (!banner) return;
    if (stale && lastQueueSnapshot) {
        banner.textContent = `Connection lost. The lists below may be out of date (last updated ${new Date(lastQueueUpdatedAt || Date.now()).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })}). Retrying…`;
        banner.hidden = false;
    } else {
        if (!stale) lastQueueUpdatedAt = Date.now();
        banner.hidden = true;
    }
}
let lastQueueUpdatedAt = 0;

// The last few patients called today. A mistaken call can be undone for a
// few minutes (the patient keeps their place), and a called patient who
// never came in can be recorded as missed instead of served.
function renderRecentlyCalled(list, undoMinutes) {
    const wrap = document.getElementById('recentlyCalled');
    const body = document.getElementById('recentlyCalledList');
    if (!wrap || !body) return;
    wrap.hidden = !canControlQueue() || list.length === 0;
    const html = list.map(p => {
        const at = p.servedAt ? new Date(p.servedAt).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }) : '';
        const date = ticketDate(p);
        const done = !!p.consultDoneAt;
        const undo = p.canUndo && !done
            ? `<button type="button" class="btn q-btn q-btn-outline" data-focus-key="undo:${escapeHtml(p.queueNum)}"
                   title="Called by mistake: put back in line, same place (within ${undoMinutes} minutes)"
                   onclick="queueAction('undo-call', '${escapeAttr(p.queueNum)}', '${escapeAttr(date)}', this)">Undo call</button>`
            : '';
        return `<li class="recent-call">
                <span class="recent-call-num">${escapeHtml(p.queueNum)}</span>
                <span class="recent-call-name">${escapeHtml(p.patientName)}<small>${p.room ? escapeHtml(p.room) + ' · ' : ''}called ${escapeHtml(at)}${p.statusUpdatedBy ? ' by ' + escapeHtml(p.statusUpdatedBy) : ''}${done ? ' · finished ' + escapeHtml(new Date(p.consultDoneAt).toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' })) : ''}</small></span>
                <span class="q-actions">${done ? '<span class="q-status q-status-SERVED">Finished</span>' : `${undo}
                    <button type="button" class="btn q-btn q-btn-danger" data-focus-key="missed:${escapeHtml(p.queueNum)}"
                        title="The patient did not come in when called"
                        onclick="queueAction('missed', '${escapeAttr(p.queueNum)}', '${escapeAttr(date)}', this)">Didn't come in</button>`}
                </span>
            </li>`;
    }).join('');
    setRows(body, html);
}

// What each queue action asks before it runs. `reasons` gives one-tap
// choices (plus "Other"); the reason is saved in the ticket's history.
// Actions without an entry here run straight away (call, check-in, verify).
const QUEUE_ACTION_ASK = {
    decline: n => ({
        title: `Decline request ${n}?`,
        message: 'The request is kept on file but never joins the queue. The patient is not notified automatically.',
        reasons: ['Duplicate request', 'Could not reach the patient', 'Date not available', 'Not a clinic concern'],
        reasonRequired: true, confirmLabel: 'Decline request', danger: true
    }),
    noshow: n => ({
        title: `Mark ${n} as no-show?`,
        message: 'They leave the line. If they arrive later today you can put them back in line.',
        reasons: ['Did not arrive', 'Did not answer when called', 'Left before being called'],
        reasonRequired: true, confirmLabel: 'Mark no-show', danger: true
    }),
    cancel: n => ({
        title: `Cancel ${n}?`,
        message: 'They leave the line. If they come back today you can put them back in line.',
        reasons: ['Patient cancelled', 'Patient left', 'Registered by mistake'],
        reasonRequired: true, confirmLabel: 'Cancel visit', danger: true
    }),
    restore: n => ({
        title: `Put ${n} back in line?`,
        message: 'Use this when the patient is here now. They join the end of the line.',
        confirmLabel: 'Put back in line'
    }),
    missed: n => ({
        title: `${n} didn't come in?`,
        message: 'They are recorded as a no-show instead of served. If they arrive later today you can put them back in line.',
        reasons: ['Not in the waiting area', 'Did not answer when called'],
        confirmLabel: 'Record as missed', danger: true
    }),
    'reject-priority': n => ({
        title: `Priority not verified for ${n}?`,
        message: 'The patient stays in line as Regular. Their place is based on when they arrived.',
        reasons: ['No ID shown', 'ID does not match', 'Not eligible'],
        reasonRequired: true, confirmLabel: 'Queue as Regular'
    })
};
const QUEUE_OPS = ['call', 'checkin', 'decline', 'noshow', 'cancel', 'restore', 'undo-call', 'missed', 'verify-priority', 'reject-priority'];
const QUEUE_OP_DONE = {
    call: n => `${n} called.`,
    checkin: n => `${n} checked in and in line.`,
    decline: n => `Request ${n} declined.`,
    noshow: n => `${n} marked as no-show.`,
    cancel: n => `${n} cancelled.`,
    restore: n => `${n} is back in line.`,
    'undo-call': n => `Call undone. ${n} is back in line in the same place.`,
    missed: n => `${n} recorded as missed.`,
    'verify-priority': n => `Priority verified for ${n}.`,
    'reject-priority': n => `${n} will be queued as Regular.`
};

// One entry point for every status change. The server re-checks that the
// change is allowed, so a stale screen can't call or close a ticket twice.
async function queueAction(op, queueNum, date, button) {
    if (!QUEUE_OPS.includes(op)) return;
    let body;
    const ask = QUEUE_ACTION_ASK[op];
    if (ask) {
        const answer = await askConfirm(ask(queueNum));
        if (!answer) return;
        body = JSON.stringify({ reason: answer.reason || null });
    }
    let roomQuery = '';
    if (op === 'call') {
        const room = await chooseRoomForCall(queueNum);
        if (room === null) return;
        if (room) roomQuery = '&room=' + encodeURIComponent(room);
    }
    const path = op === 'verify-priority' ? `priority/${encodeURIComponent(queueNum)}/verify`
        : op === 'reject-priority' ? `priority/${encodeURIComponent(queueNum)}/reject`
        : `${op}/${encodeURIComponent(queueNum)}`;
    await withBusy(button, null, async () => {
        try {
            const res = await fetch(`${QUEUE_API}/${path}?date=${encodeURIComponent(date || currentViewingDate)}${roomQuery}`, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: body || '{}'
            });
            if (!res.ok) {
                const err = await res.json().catch(() => ({}));
                notify(err.error || "Could not update the ticket. Please try again.", 'error');
            } else if (op === 'call') {
                notifyCalled(queueNum, date || currentViewingDate);
            } else {
                notify(QUEUE_OP_DONE[op](queueNum), 'success');
            }
        } catch (err) {
            console.error(err);
            notify("Could not reach the server. Nothing was changed.", 'error');
        }
    });
    await updateQueueUI();
    await updateDashboardStats();
    if (lastQueueSearch) await runQueueSearch(lastQueueSearch);
}

// After a call, offer Undo for a few seconds right where the eye is.
function notifyCalled(queueNum, date, detail) {
    notify(`Now serving ${queueNum}${detail ? ' – ' + detail : ''}.`, 'success', {
        action: { label: 'Undo', run: () => queueAction('undo-call', queueNum, date) }
    });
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
    saveButton.innerText = 'Loading…';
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
    saveButton.innerText = mode === 'confirm' ? 'Confirm appointment' : 'Save new time';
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
        if (at < new Date(Date.now() - 5 * 60000) && !await askConfirm({
            title: `${formatTime(time)} has already passed`,
            message: 'Use this time anyway? Times more than 30 minutes in the past are refused.',
            confirmLabel: 'Use this time'
        })) return;
    }
    // Warn (not block) if another patient already has this exact time.
    const clash = Array.from(document.querySelectorAll('#scheduleTaken strong'))
        .some(el => el.innerText === formatTime(time));
    if (clash && !await askConfirm({
        title: `${formatTime(time)} is already taken`,
        message: 'Another patient already has this time. Book this patient at the same time anyway?',
        confirmLabel: 'Book same time'
    })) return;

    const { mode, queueNum, date } = scheduleTarget;
    const saveButton = document.getElementById('scheduleSave');
    if (saveButton.disabled) return;
    saveButton.disabled = true;
    saveButton.innerText = 'Saving…';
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
        saveButton.innerText = mode === 'confirm' ? 'Confirm appointment' : 'Save new time';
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
            ? list.slice(0, 3).map((p, i) => `${i === 0 ? '<strong>' : ''}${escapeHtml(p.queueNum)} ${escapeHtml(p.patientName)}${i === 0 ? '</strong>' : ''} <small style="color:var(--ink-3);">(${escapeHtml(p.reason)})</small>`).join(' &rarr; ')
            : 'No one in line yet.';
    } catch (err) {
        el.innerText = '--';
    }
}

async function callNextPatient(button, room) {
    const out = document.getElementById('callNextResult');
    const date = currentViewingDate;
    const target = room || await chooseRoomForCall();
    if (target === null) return;
    await withBusy(button || document.querySelector('.call-next-btn'), 'Calling…', async () => {
        try {
            const res = await fetch(`${QUEUE_API}/call-next?date=${encodeURIComponent(date)}${target ? '&room=' + encodeURIComponent(target) : ''}`, { method: 'POST' });
            const data = await res.json().catch(() => ({}));
            if (!res.ok) {
                if (out) { out.dataset.tone = 'error'; out.innerText = data.error || 'Could not call the next patient.'; }
            } else {
                if (out) {
                    out.dataset.tone = 'success';
                    out.innerText = `Now serving ${data.ticket.queueNum} – ${data.ticket.patientName}${data.room ? ' → ' + data.room : ''}. ${data.reason}.`;
                }
                notifyCalled(data.ticket.queueNum, date, data.room ? 'go to ' + data.room : '');
            }
        } catch (err) {
            console.error(err);
            if (out) { out.dataset.tone = 'error'; out.innerText = 'Could not reach the server. Nobody was called.'; }
        }
    });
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
            body.innerHTML = `<tr><td colspan="7" class="queue-empty" style="color:var(--danger);">${escapeHtml((data && data.error) || 'Search failed.')}</td></tr>`;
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
                <td>${queueActions(p)}
                    <button type="button" class="btn q-btn q-btn-quiet" onclick="showTicketHistory('${escapeAttr(p.queueNum)}', '${escapeAttr(ticketDate(p))}')">History</button>
                </td>
            </tr>`).join('');
    } catch (err) {
        console.error(err);
        body.innerHTML = `<tr><td colspan="7" class="queue-empty queue-error">Could not reach the server.</td></tr>`;
    }
}

// Every change made to one ticket: who, when, and why.
const HISTORY_ACTION_TEXT = {
    register: 'Registered', confirm: 'Appointment set', reschedule: 'Time changed', 'check-in': 'Checked in',
    call: 'Called', 'undo-call': 'Call undone', missed: "Didn't come in", 'no-show': 'No-show', cancel: 'Cancelled',
    decline: 'Declined', 're-queue': 'Back in line', 'verify-priority': 'Priority verified',
    'reject-priority': 'Priority not verified', 'auto-close': 'Closed at end of day'
};
async function showTicketHistory(queueNum, date) {
    let events;
    try {
        const res = await fetch(`${QUEUE_API}/history/${encodeURIComponent(queueNum)}?date=${encodeURIComponent(date)}`);
        if (!res.ok) throw new Error('history failed');
        events = await res.json();
    } catch (err) {
        console.error(err);
        notify('Could not load the history for this ticket.', 'error');
        return;
    }
    const rows = events.length
        ? events.map(e => `<li><time>${escapeHtml(new Date(e.at).toLocaleString([], { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }))}</time>
                <strong>${escapeHtml(HISTORY_ACTION_TEXT[e.action] || e.action)}</strong>
                ${e.newTime ? ` · ${e.oldTime ? escapeHtml(formatTime(e.oldTime)) + ' → ' : ''}${escapeHtml(formatTime(e.newTime))}` : ''}
                ${e.note ? `<span class="history-note">${escapeHtml(e.note)}</span>` : ''}
                <span class="history-by">${escapeHtml(e.by || '')}</span></li>`).join('')
        : '<li>No changes recorded. Tickets created before history tracking started have no entries.</li>';
    showPanel(`History for ${queueNum} · ${formatLongDate(date)}`, `<ol class="history-list">${rows}</ol>`);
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
        if (term.length < 2) { notify('Type at least 2 letters of the name or ticket number.', 'error'); return; }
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
    if (!p) { notify('Ticket not found. Refresh the queue and try again.', 'error'); return; }
    if (p.ticketType === 'Online') {
        printQueueTicket(p.queueNum, 'Online', {
            date: formatLongDate(p.preferredDate || ticketDate(p)),
            time: formatTime(p.scheduledTime),
            confirmed: p.status !== 'PENDING'
        }, null, p.createdAt);
    } else {
        printQueueTicket(p.queueNum, 'Walk-in', null, null, p.createdAt);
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
            notify(res.status === 429
                ? "Too many requests from this device. Please wait a few minutes, or ask at the reception desk."
                : res.status === 401 || res.status === 403
                    ? "Walk-in tickets can only be taken on the clinic's registration kiosk."
                    : (data.error || "Registration failed. Please check the form and try again."), 'error');
            return null;
        }
        return data;
    } catch (err) {
        console.error(err);
        notify("Could not reach the server. You are not registered yet; please try again.", 'error');
        return null;
    }
}

// Shows the patient their number on screen (the paper slip may not print,
// and a phone has no printer). Stays until they press Done.
function showTicketDialog({ kind, queueNum, lines, note, printLabel, onPrint }) {
    const dlg = document.getElementById('ticketDialog');
    setText('ticketDialogKind', kind);
    setText('displayQueueNumber', queueNum);
    const list = document.getElementById('ticketDialogLines');
    list.replaceChildren(...lines.filter(Boolean).map(t => { const p = document.createElement('p'); p.textContent = t; return p; }));
    setText('ticketDialogNote', note || '');
    document.getElementById('ticketDialogNote').hidden = !note;
    const print = document.getElementById('ticketDialogPrint');
    print.textContent = printLabel;
    print.onclick = onPrint;
    dlg.showModal();
    document.getElementById('ticketDialogDone').focus();
}

document.getElementById('registrationForm').addEventListener('submit', async function (e) {
    e.preventDefault();
    const form = this;
    const val = id => document.getElementById(id).value.trim();

    // The server assigns the queue number and saves the patient's info
    // into Patient Records at the same time.
    const ticket = await withBusy(form.querySelector('button[type="submit"]'), 'Getting your number…', () =>
        submitRegistration('walkin', {
            lastName: val('walkInLastName'),
            firstName: val('walkInFirstName'),
            middleName: val('walkInMiddleName'),
            patientCategory: document.getElementById('walkInType').value || "Regular",
            bday: document.getElementById('walkInDob').value,
            gender: document.getElementById('walkInGender').value,
            contact: val('walkInContact').replace(/[\s-]/g, ''),
            address: val('walkInAddress'),
            reasonForVisit: val('walkInReason')
        }));
    if (!ticket) return;

    // Walk-ins are first come, first served (verified Senior Citizen / PWD /
    // Pregnant first) and fill the gaps between online appointments, so the
    // slip shows how many are ahead right now.
    const aheadText = typeof ticket.ahead === 'number'
        ? (ticket.ahead === 0 ? t('next') : t('ahead', { n: ticket.ahead }))
        : null;
    const priorityNote = ticket.priorityPending
        ? t('showId', { what: ticket.patientCategory === 'Pregnant' ? t('prenatal') : t('idOf', { c: ticket.patientCategory }) })
        : null;
    printQueueTicket(ticket.queueNum, "Walk-in", null, [aheadText, ticket.priorityPending ? `${ticket.patientCategory}: show ID at reception` : null].filter(Boolean).join(' '), ticket.createdAt);
    form.reset();
    document.getElementById('walkInAge').value = '';
    showTicketDialog({
        kind: t('walkInKind'),
        queueNum: ticket.queueNum,
        lines: [aheadText, t('waitHere')],
        note: priorityNote,
        printLabel: t('printAgain'),
        onPrint: () => printQueueTicket(ticket.queueNum, "Walk-in", null, aheadText, ticket.createdAt)
    });
    if (currentUser && !isKiosk()) { updateDashboardStats(); updateQueueUI(); }
});

function closeTicketDialog() {
    const dlg = document.getElementById('ticketDialog');
    if (dlg && dlg.open) dlg.close();
    showWelcome();
}

document.getElementById('onlineRegistrationForm').addEventListener('submit', async function (e) {
    e.preventDefault();
    const form = this;
    const val = id => document.getElementById(id).value.trim();
    const preferredDate = document.getElementById('onlineDate').value;

    if (preferredDate < getTodayString()) {
        notify("Choose today or a later date for your visit.", 'error');
        document.getElementById('onlineDate').focus();
        return;
    }

    const ticket = await withBusy(form.querySelector('button[type="submit"]'), 'Sending…', () => submitRegistration('online', {
        lastName: val('onlineLastName'),
        firstName: val('onlineFirstName'),
        middleName: val('onlineMiddleName'),
        patientCategory: document.getElementById('onlineType').value || "Regular",
        bday: document.getElementById('onlineDob').value,
        gender: document.getElementById('onlineGender').value,
        contact: val('onlineContact').replace(/[\s-]/g, ''),
        address: val('onlineAddress'),
        reasonForVisit: val('onlineReason'),
        preferredDate: preferredDate || null
    }));
    if (!ticket) return;

    const contact = val('onlineContact');
    latestAppointmentRequest = { queueNum: ticket.queueNum, date: formatLongDate(preferredDate), createdAt: ticket.createdAt };
    form.reset();
    document.getElementById('onlineAge').value = '';
    showTicketDialog({
        kind: t('requestKind'),
        queueNum: ticket.queueNum,
        lines: [
            t('requestedDate', { d: latestAppointmentRequest.date }),
            t('willCall', { c: contact }),
            t('checkInOnDay')
        ],
        note: PRIORITY_CATEGORIES.includes(ticket.patientCategory)
            ? t('bringId', { what: ticket.patientCategory === 'Pregnant' ? t('prenatal') : t('idOf', { c: ticket.patientCategory }) })
            : null,
        printLabel: t('printRequest'),
        onPrint: printAppointmentRequest
    });
    if (currentUser && !isKiosk()) { updateDashboardStats(); updateQueueUI(); }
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
            const u = document.getElementById('adminUser').value.trim();
            const p = document.getElementById('adminPass').value;
            const errorEl = document.getElementById('adminLoginError');
            if (errorEl) errorEl.textContent = '';
            await withBusy(adminForm.querySelector('button[type="submit"]'), 'Signing in…', async () => {
                try {
                    const res = await fetch('/api/auth/login', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({ username: u, password: p })
                    });
                    if (!res.ok) {
                        const data = await res.json().catch(() => ({}));
                        const message = res.status === 429
                            ? (data.error || 'Too many sign-in attempts. Wait a minute and try again.')
                            : 'The username or password is not correct. Check Caps Lock and try again.';
                        if (errorEl) errorEl.textContent = message; else notify(message, 'error');
                        document.getElementById('adminPass').select();
                        return;
                    }
                    const user = await res.json();
                    if (isWrongAccountForKioskApp(user)) {
                        try { await fetch('/api/auth/logout', { method: 'POST' }); } catch (err) { console.error(err); }
                        if (errorEl) errorEl.textContent = KIOSK_APP_ONLY_MESSAGE; else notify(KIOSK_APP_ONLY_MESSAGE, 'error');
                        document.getElementById('adminPass').value = '';
                        return;
                    }
                    currentUser = user;
                    document.getElementById('adminLoginForm').reset();
                    showDashboard();
                } catch (err) {
                    console.error(err);
                    if (errorEl) errorEl.textContent = 'Could not reach the server. Check the connection and try again.';
                }
            });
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
                notify("Enter the Hospital Case #, or open this form from the patient's profile (Patient Records → View).", 'error');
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
                notify("Medical Examination saved to the patient's profile.", 'success');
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
        if (avgNote && stats.avgConsultMinutes != null)
            avgNote.innerText += ` · consultations average ${stats.avgConsultMinutes} min`;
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
    printQueueTicket(latestAppointmentRequest.queueNum, 'Appointment Request', latestAppointmentRequest, null, latestAppointmentRequest.createdAt);
}

function closeQueueModal() {
    latestAppointmentRequest = null;
    closeTicketDialog();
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
    const dashboard = document.getElementById('dashboardState');
    // Only signed-in staff with the dashboard open need live data; the
    // patient screen and the kiosk do not poll.
    if (queuePollInProgress || (scheduleDialog && scheduleDialog.open) || screenLocked ||
        !currentUser || isKiosk() || !dashboard || dashboard.style.display === 'none') return;

    queuePollInProgress = true;
    try {
        await Promise.all([updateQueueUI(), updateDashboardStats()]);
        const myTab = document.getElementById('tab-mypatients');
        if (isClinician() && myTab && myTab.style.display !== 'none') await loadMyPatients();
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
        diagnosis: r.diagnosis || '',
        updatedAt: r.updatedAt || null,
        updatedBy: r.updatedBy || ''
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

// --- PATIENT RECORDS: search across all visits ---
// One row per patient. Visits are joined only when last name, first name and
// birthday match (server side); the same name with a different birthday is a
// different person and is flagged, so histories are never mixed.
let recordsPage = 1;
let recordsSearchTimer = null;
let recordsRequest = 0;
const RECORDS_PAGE_SIZE = 25;

function recordsRange() {
    const range = document.getElementById('rfRange').value;
    const today = new Date();
    const back = days => { const d = new Date(); d.setDate(d.getDate() - days); return toDateString(d); };
    switch (range) {
        case 'today': return { from: getTodayString(), to: getTodayString() };
        case '7': return { from: back(6), to: getTodayString() };
        case '30': return { from: back(29), to: getTodayString() };
        case 'month': return { from: toDateString(new Date(today.getFullYear(), today.getMonth(), 1)), to: getTodayString() };
        case 'year': return { from: `${today.getFullYear()}-01-01`, to: getTodayString() };
        case 'custom': return { from: document.getElementById('rfFrom').value, to: document.getElementById('rfTo').value };
        default: return { from: '', to: '' };
    }
}

function recordsQueryString() {
    const v = id => (document.getElementById(id) || {}).value || '';
    const { from, to } = recordsRange();
    const params = new URLSearchParams();
    const add = (k, val) => { if (val) params.set(k, val); };
    add('q', v('rfQuery').trim()); add('from', from); add('to', to);
    add('sex', v('rfSex')); add('type', v('rfType')); add('form', v('rfForm'));
    add('ageMin', v('rfAgeMin')); add('ageMax', v('rfAgeMax')); add('sort', v('rfSort') || 'recent');
    params.set('page', String(recordsPage)); params.set('pageSize', String(RECORDS_PAGE_SIZE));
    return params.toString();
}

async function updateTableUI() {
    const tableBody = document.getElementById('patientRecordsBody');
    if (!tableBody || !document.getElementById('recordsFilters')) return;
    const mine = ++recordsRequest;
    const countEl = document.getElementById('recordsCount');
    let data;
    try {
        const res = await fetch(`/api/records/search?${recordsQueryString()}`);
        data = await res.json().catch(() => ({}));
        if (!res.ok) throw new Error(data.error || 'Search failed.');
    } catch (err) {
        if (mine !== recordsRequest) return;
        console.error(err);
        setRows(tableBody, `<tr><td colspan="8" class="queue-empty queue-error">${escapeHtml(err.message || 'Could not load patient records.')}</td></tr>`);
        return;
    }
    if (mine !== recordsRequest) return; // a newer search already answered

    const total = data.total || 0;
    const pages = Math.max(1, Math.ceil(total / RECORDS_PAGE_SIZE));
    if (countEl) countEl.textContent = `${total} patient${total === 1 ? '' : 's'}${data.truncated ? ' (narrow the dates to see all)' : ''}`;
    setText('rfPageInfo', total ? `Page ${recordsPage} of ${pages}` : '');
    document.getElementById('rfPrev').disabled = recordsPage <= 1;
    document.getElementById('rfNext').disabled = recordsPage >= pages;

    const items = data.items || [];
    if (!items.length) {
        setRows(tableBody, `<tr><td colspan="8" class="queue-empty">No patients match these filters. Try fewer words, or set Visit date to “All dates”.</td></tr>`);
        return;
    }
    const isAdmin = currentUser && currentUser.role === 'Admin';
    setRows(tableBody, items.map(p => {
        const name = `${p.lastName || ''}, ${p.firstName || ''}${p.middleName ? ' ' + p.middleName : ''}`;
        const forms = (p.forms || []).map(f => `<span class="form-chip">${escapeHtml(f)}</span>`).join(' ');
        return `<tr>
            <td><strong>${escapeHtml(name)}</strong>
                ${p.bday ? `<small class="q-sub">Born ${escapeHtml(formatLongDate(p.bday))}</small>` : '<small class="q-sub">No birthday on file</small>'}
                ${p.sameNameOther ? '<small class="same-name-flag">Same name, different birthday: check before opening</small>' : ''}
                ${p.address ? `<small class="q-sub">${escapeHtml(p.address)}</small>` : ''}</td>
            <td>${escapeHtml(p.age ?? '—')} / ${escapeHtml(p.sex || '—')}${p.patientType && p.patientType !== 'Regular' ? `<small class="q-sub">${escapeHtml(p.patientType)}</small>` : ''}</td>
            <td>${escapeHtml(p.contact || '—')}</td>
            <td>${escapeHtml(p.visits)}</td>
            <td>${escapeHtml(formatLongDate(p.lastVisit))}${p.visits > 1 ? `<small class="q-sub">first ${escapeHtml(formatLongDate(p.firstVisit))}</small>` : ''}</td>
            <td>${escapeHtml((p.caseNos || []).join(', ') || '—')}</td>
            <td>${forms || '—'}</td>
            <td><div class="q-actions">
                <button type="button" class="btn q-btn q-btn-outline" onclick="viewPatientRecord(${Number(p.latestId)})">Open latest</button>
                ${p.visits > 1 ? `<button type="button" class="btn q-btn q-btn-quiet" onclick="showPatientVisits('${escapeAttr(p.key)}', '${escapeAttr(name)}')">All ${escapeHtml(p.visits)} visits</button>` : ''}
                ${isAdmin ? `<button type="button" class="btn q-btn q-btn-danger" onclick="deletePatientRecord(${Number(p.latestId)})" title="Remove the latest visit record">Remove</button>` : ''}
            </div></td>
        </tr>`;
    }).join(''));
}

// Every visit of one patient, newest first, each one openable.
async function showPatientVisits(key, name) {
    let visits;
    try {
        const res = await fetch(`/api/records/visits?key=${encodeURIComponent(key)}`);
        if (!res.ok) throw new Error('visits failed');
        visits = await res.json();
    } catch (err) {
        console.error(err);
        notify('Could not load this patient’s visits.', 'error');
        return;
    }
    const rows = visits.map(v => `<li>
            <time>${escapeHtml(formatLongDate(v.serviceDate))}</time>
            <strong>${escapeHtml(v.chiefComplaint || 'No complaint recorded')}</strong>
            ${v.diagnosis ? `<span class="history-note">Diagnosis: ${escapeHtml(v.diagnosis)}</span>` : ''}
            <span class="history-by">${[v.queueNum && 'Ticket ' + v.queueNum, v.caseNo && 'Case ' + v.caseNo, (v.forms || []).join(', ')].filter(Boolean).map(escapeHtml).join(' · ')}</span>
            <button type="button" class="btn q-btn q-btn-outline visit-open" onclick="document.querySelector('.ask-panel .btn-primary').click(); viewPatientRecord(${Number(v.id)})">Open this visit</button>
        </li>`).join('');
    showPanel(`${name}: ${visits.length} visit${visits.length === 1 ? '' : 's'}`, `<ol class="history-list visit-list">${rows}</ol>`);
}

(function wireRecordsFilters() {
    const form = document.getElementById('recordsFilters');
    if (!form) return;
    const rerun = (delay) => {
        clearTimeout(recordsSearchTimer);
        recordsSearchTimer = setTimeout(() => { recordsPage = 1; updateTableUI(); }, delay);
    };
    form.addEventListener('submit', e => { e.preventDefault(); rerun(0); });
    form.addEventListener('input', e => rerun(e.target.id === 'rfQuery' || e.target.type === 'number' ? 350 : 0));
    form.addEventListener('change', e => {
        if (e.target.id === 'rfRange') form.querySelectorAll('.rf-custom').forEach(el => { el.hidden = e.target.value !== 'custom'; });
        rerun(0);
    });
    document.getElementById('rfClear').addEventListener('click', () => {
        form.reset();
        form.querySelectorAll('.rf-custom').forEach(el => { el.hidden = true; });
        rerun(0);
    });
    document.getElementById('rfPrev').addEventListener('click', () => { if (recordsPage > 1) { recordsPage--; updateTableUI(); } });
    document.getElementById('rfNext').addEventListener('click', () => { recordsPage++; updateTableUI(); });
})();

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
                <td>${(Object.keys(p.forms || {}).length ? Object.keys(p.forms) : [p.formType]).filter(Boolean).map(f => `<span class="badge badge-info" style="display:inline-block; margin:1px; background:var(--accent-tint); color:var(--accent); padding:4px 8px; border-radius:4px; font-size:0.75rem;">${escapeHtml(f)}</span>`).join(' ')}</td>
                <td>${escapeHtml(currentViewingDate)}</td>
                <td><span class="q-status q-status-SERVED">Submitted</span></td>
                <td>
                    <button type="button" class="btn q-btn q-btn-outline" onclick="viewPatientRecord(${id})">View</button>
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
            notify(data.error || "The record was not saved.", 'error');
            return null;
        }
        await updateTableUI();
        return data;
    } catch (err) {
        console.error(err);
        notify("Could not reach the server. The record was not saved; please try again.", 'error');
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
        notify("Enter the Hospital Case #, or open this form from the patient's profile.", 'error');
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
        notify("Case Investigation saved" + (saved.caseNo ? " for Case #" + saved.caseNo + "." : "."), 'success');
        clearFormAfterSave(form);
    }
});

document.querySelector('.pedia-form').addEventListener('submit', async function (e) {
    e.preventDefault();
    const form = this;
    const caseNo = document.getElementById('pedia-case-num').value.trim();
    if (!linkedRecordId && !caseNo) {
        notify("Enter the Hospital Case #, or open this form from the patient's profile.", 'error');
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
        notify("Pedia record saved.", 'success');
        clearFormAfterSave(form);
    }
});

document.querySelector('#tab-childhealth .case-form').addEventListener('submit', async function (e) {
    e.preventDefault();
    const form = this;
    const caseNo = document.getElementById('child-case-num').value.trim();
    if (!linkedRecordId && !caseNo) {
        notify("Enter the Hospital Case #, or open this form from the patient's profile.", 'error');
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
        notify("Child Health record saved.", 'success');
        clearFormAfterSave(form);
    }
});

// Admin only. The record is hidden from every list, not erased: the server
// keeps a full copy with who removed it, when, and why.
async function deletePatientRecord(id) {
    const rec = ((patientFormDataByDate[currentViewingDate] || {})[id] || {}).details || {};
    const name = [rec.lastName, rec.firstName].filter(Boolean).join(', ') || 'this patient';
    const answer = await askConfirm({
        title: `Remove the record for ${name}?`,
        message: 'It disappears from Patient Records and the Summary. A copy is kept in the audit log, and its case number can be used again.',
        reasons: ['Duplicate record', 'Wrong patient', 'Test entry'],
        reasonRequired: true,
        confirmLabel: 'Remove record',
        danger: true
    });
    if (!answer) return;
    try {
        const res = await fetch(`/api/records/${id}`, {
            method: 'DELETE',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ reason: answer.reason })
        });
        if (!res.ok) {
            const data = await res.json().catch(() => ({}));
            notify(res.status === 403 ? 'Only an administrator can remove patient records.' : (data.error || 'The record was not removed.'), 'error');
            return;
        }
        if (patientFormDataByDate[currentViewingDate]) delete patientFormDataByDate[currentViewingDate][id];
        notify(`Record for ${name} removed.`, 'success');
        await updateTableUI();
        await updateSummaryTableUI();
    } catch (err) {
        console.error(err);
        notify("Could not reach the server. The record was not removed.", 'error');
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
            notify("Could not load this patient's record. Check the connection and try again.", 'error');
            return;
        }
    }
    currentProfileId = rec.id;
    currentProfileUpdatedAt = rec.updatedAt || null;

    const tabs = ['overview', 'mypatients', 'medicines', 'prenatal', 'immunization', 'ncd', 'referrals', 'queue', 'records', 'forms', 'pedia', 'childhealth', 'checkup', 'single-record', 'summary', 'manageusers'];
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
            span.style.color = 'var(--success)';
            span.style.fontWeight = 'bold';
            span.style.fontSize = '0.75rem';
        }
    });

    loadProfileDispensed(rec.id);
    const back = document.getElementById('profileBackBtn');
    if (back) back.textContent = profileReturnTab === 'mypatients' ? '← Back to my patients' : '← Back to patient records';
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
                diagnosis: val('viewDiagnosis'),
                expectedUpdatedAt: currentProfileUpdatedAt
            })
        });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            if (data.stale) {
                // Someone else saved first: never overwrite their work silently.
                status.innerText = 'Not saved';
                notify(data.error, 'error', {
                    action: { label: 'Reload record', run: () => reloadProfileFromServer(currentProfileId) },
                    duration: 0
                });
            } else {
                notify(data.error || "Could not save the profile.", 'error');
            }
            return;
        }
        const rec = mapRecord(data);
        currentProfileUpdatedAt = rec.updatedAt || null;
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
        notify("Could not reach the server. The profile was not saved; your changes are still on screen.", 'error');
    }
}

let currentProfileUpdatedAt = null;

// Drops the cached copy and shows the record as it is now on the server.
async function reloadProfileFromServer(id) {
    if (!id) return;
    Object.values(patientFormDataByDate).forEach(day => { if (day && day[id]) delete day[id]; });
    await viewPatientRecord(id);
}

function backToRecords() { switchTab(profileReturnTab || 'records'); }
function backToProfile() {
    if (currentProfileId) {
        // switchTab() reset the way back; keep it while moving between a
        // patient's forms and profile.
        profileReturnTab = profileReturnFromForm;
        viewPatientRecord(currentProfileId);
    }
    else { switchTab(profileReturnTab || 'records'); }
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
    profileReturnFromForm = profileReturnTab;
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
// --- Row "More" menus ---
// The lists sit in scrolling, clipped boxes, so an open menu is placed in
// window coordinates (position: fixed) next to its button and closes on an
// outside click, Esc, scrolling, or when another menu opens.
document.addEventListener('toggle', e => {
    const menu = e.target;
    if (!(menu instanceof HTMLDetailsElement) || !menu.classList.contains('q-more')) return;
    if (!menu.open) return;
    document.querySelectorAll('details.q-more[open]').forEach(other => { if (other !== menu) other.open = false; });
    const panel = menu.querySelector('.q-more-menu');
    const button = menu.querySelector('summary').getBoundingClientRect();
    panel.style.visibility = 'hidden';
    requestAnimationFrame(() => {
        const box = panel.getBoundingClientRect();
        const below = button.bottom + 4 + box.height <= window.innerHeight - 8;
        panel.style.top = `${below ? button.bottom + 4 : Math.max(8, button.top - 4 - box.height)}px`;
        panel.style.left = `${Math.max(8, Math.min(button.right - box.width, window.innerWidth - box.width - 8))}px`;
        panel.style.visibility = '';
        const first = panel.querySelector('button');
        if (first) first.focus({ preventScroll: true });
    });
}, true);
function closeRowMenus(except) {
    document.querySelectorAll('details.q-more[open]').forEach(m => { if (m !== except) m.open = false; });
}
document.addEventListener('click', e => { closeRowMenus(e.target.closest('details.q-more')); });
document.addEventListener('keydown', e => {
    if (e.key !== 'Escape') return;
    const open = document.querySelector('details.q-more[open]');
    if (open) { open.open = false; open.querySelector('summary').focus(); }
});
document.addEventListener('scroll', () => closeRowMenus(), true);
window.addEventListener('resize', () => closeRowMenus());

// ======================================================================
// MY PATIENTS (Doctor / Nurse)
// The patients the desk called to the room the Admin assigned this
// doctor/nurse, newest first. "Assisting now" is the one in the room; the
// buttons open the patient's profile, vital signs or forms. The server only
// returns this person's own room.
// ======================================================================
let profileReturnTab = 'records';
let profileReturnFromForm = 'records';
let myPatientsLoading = false;
let lastAssistingNum = null;

async function loadMyPatients() {
    if (myPatientsLoading || !isClinician()) return;
    myPatientsLoading = true;
    try {
        const res = await fetch('/api/queue/my-patients', { cache: 'no-store' });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) throw new Error(data.error || 'Could not load your patients.');
        renderMyPatients(data);
    } catch (err) {
        console.error(err);
        setRows(document.getElementById('mpCurrent'),
            `<p class="mp-error" role="alert">Could not load your patients. Check the connection; this page retries every few seconds.</p>`);
    } finally {
        myPatientsLoading = false;
    }
}

function mpFullName(p) {
    const r = p.record;
    if (r && (r.lastName || r.firstName)) {
        return [r.lastName, [r.firstName, r.middleName].filter(Boolean).join(' ')].filter(Boolean).join(', ');
    }
    return p.patientName || 'Unknown patient';
}

function mpProgress(p) {
    const r = p.record;
    if (!r) return '<span class="mp-step is-missing">No record</span>';
    const nurse = currentUser && currentUser.role === 'Nurse';
    const steps = [
        `<span class="mp-step ${r.hasVitals ? 'is-done' : ''}">${r.hasVitals ? '✔' : '○'} Vital signs</span>`,
        `<span class="mp-step ${r.hasDiagnosis ? 'is-done' : ''}">${r.hasDiagnosis ? '✔' : '○'} Diagnosis${nurse ? ' (doctor)' : ''}</span>`
    ];
    if (r.forms && r.forms.length) steps.push(`<span class="mp-step is-done">✔ ${r.forms.map(escapeHtml).join(', ')}</span>`);
    return steps.join('');
}

function mpVital(label, value, unit) {
    return `<div class="mp-vital"><dt>${label}</dt><dd>${value ? escapeHtml(value) + (unit ? ` <small>${unit}</small>` : '') : '<span class="mp-muted">-</span>'}</dd></div>`;
}

function renderMyPatients(data) {
    const nurse = currentUser && currentUser.role === 'Nurse';
    setText('mpRoom', data.room ? data.room : 'No room assigned');
    setText('mpRoomSub', data.room
        ? (data.onDuty ? 'You are In. The desk can send patients to your room.' : 'You are Out. The desk will not send new patients to you.')
        : 'Ask the Admin to assign your room under Staff accounts.');
    setRows(document.getElementById('mpDuty'), data.room
        ? `<button type="button" class="btn ${data.onDuty ? 'outline-btn' : 'btn-primary'} mp-btn" data-focus-key="mpduty"
               onclick="setMyDuty(${!data.onDuty}, this).then(loadMyPatients)">${data.onDuty ? 'Time out' : 'Time in'}</button>`
        : '');

    const patients = data.patients || [];
    const current = patients.find(p => p.isCurrent);
    const badge = document.getElementById('myPatientsBadge');
    if (badge) { badge.textContent = current ? '1' : ''; badge.style.display = current ? '' : 'none'; }
    if (current && lastAssistingNum !== null && current.queueNum !== lastAssistingNum) {
        notify(`${current.queueNum} ${mpFullName(current)} was sent to ${data.room}.`, 'info');
    }
    lastAssistingNum = current ? current.queueNum : '';

    const currentEl = document.getElementById('mpCurrent');
    if (!data.room) {
        setRows(currentEl, '<p class="mp-empty-big">You have no room yet, so no patients are sent to you.</p>');
    } else if (!current) {
        setRows(currentEl, `<p class="mp-empty-big">No patient in ${escapeHtml(data.room)} right now.</p>
            <p class="mp-muted">${data.onDuty ? 'When the desk calls the next patient to your room, they appear here.' : 'Press Time in when you are ready to receive patients.'}</p>`);
    } else {
        const r = current.record;
        const priority = PRIORITY_CATEGORIES.includes(current.patientCategory);
        const facts = r ? [r.age ? `${escapeHtml(r.age)} yrs` : '', escapeHtml(r.gender || ''), r.bday ? `Born ${escapeHtml(r.bday)}` : '',
                           r.caseNo ? `Case #${escapeHtml(r.caseNo)}` : 'No case no. yet'].filter(Boolean).join(' · ') : '';
        const rid = r ? r.id : null;
        const done = `<button type="button" class="btn outline-btn mp-btn mp-done" data-focus-key="mpdone"
                        onclick="markRoomDone('${escapeAttr(data.room)}', this).then(loadMyPatients)">Done, ready for next</button>`;
        setRows(currentEl, `
            <div class="mp-patient">
                <div class="mp-patient-head">
                    <span class="mp-num">${escapeHtml(current.queueNum)}</span>
                    <div>
                        <p class="mp-name">${escapeHtml(mpFullName(current))}</p>
                        <p class="mp-facts">${facts}</p>
                        <p class="mp-tags">
                            <span class="mp-tag">${escapeHtml(current.ticketType)}</span>
                            ${priority ? `<span class="mp-tag is-priority">${escapeHtml(current.patientCategory)}${current.priorityVerified ? '' : ' (not verified)'}</span>` : ''}
                            <span class="mp-muted">Called ${escapeHtml(roomTime(current.servedAt))}</span>
                        </p>
                    </div>
                </div>
                ${r ? `
                <div class="mp-grid">
                    <div>
                        <h3 class="mp-sub">Reason for visit</h3>
                        <p class="mp-complaint">${r.chiefComplaint ? escapeHtml(r.chiefComplaint) : '<span class="mp-muted">Not given</span>'}</p>
                        <h3 class="mp-sub">Contact</h3>
                        <p class="mp-muted">${escapeHtml(r.contact || '-')} · ${escapeHtml(r.address || '-')}</p>
                    </div>
                    <div>
                        <h3 class="mp-sub">Vital signs</h3>
                        <dl class="mp-vitals">
                            ${mpVital('Blood pressure', r.bloodPressure, 'mmHg')}
                            ${mpVital('Temperature', r.temperature, '°C')}
                            ${mpVital('Heart rate', r.heartRate, 'bpm')}
                            ${mpVital('Weight', r.weight, 'kg')}
                            ${mpVital('Height', r.height, 'cm')}
                        </dl>
                    </div>
                </div>
                <p class="mp-progress">${mpProgress(current)}</p>
                <div class="mp-actions">
                    <button type="button" class="btn btn-primary mp-btn" data-focus-key="mpstart" onclick="openMyPatient(${rid}, ${nurse ? "'vitals'" : "'diagnosis'"})">${nurse ? 'Record vital signs' : 'Start consultation'}</button>
                    ${nurse ? '' : `<button type="button" class="btn outline-btn mp-btn" data-focus-key="mpexam" onclick="openMyPatient(${rid}, 'checkup')">Medical examination</button>`}
                    <button type="button" class="btn outline-btn mp-btn" data-focus-key="mpprofile" onclick="openMyPatient(${rid})">Full patient record</button>
                    ${done}
                </div>`
                : `<p class="mp-error">No patient record was found for this ticket. Search for the patient under Patient records.</p>
                <div class="mp-actions">${done}</div>`}
            </div>`);
    }

    const seen = patients.filter(p => p !== current);
    setText('mpSeenCount', seen.length ? `${seen.length} patient${seen.length === 1 ? '' : 's'}` : '');
    setRows(document.getElementById('mpSeenBody'), seen.length
        ? seen.map(p => `
            <tr>
                <td><strong>${escapeHtml(p.queueNum)}</strong></td>
                <td>${escapeHtml(mpFullName(p))}</td>
                <td>${p.record && p.record.chiefComplaint ? escapeHtml(p.record.chiefComplaint) : '<span class="mp-muted">-</span>'}</td>
                <td>${escapeHtml(roomTime(p.servedAt))}</td>
                <td>${p.consultDoneAt ? escapeHtml(roomTime(p.consultDoneAt)) : '<span class="mp-muted">-</span>'}</td>
                <td><span class="mp-progress">${mpProgress(p)}</span></td>
                <td>${p.record ? `<button type="button" class="user-action-btn reset" data-focus-key="mpopen-${escapeAttr(p.queueNum)}" onclick="openMyPatient(${p.record.id})">Open</button>` : ''}</td>
            </tr>`).join('')
        : `<tr><td colspan="7" class="mp-empty">No other patients in your room today.</td></tr>`);
}

// Opens the patient's profile (always fresh from the server). focus:
// 'vitals' -> blood pressure field, 'diagnosis' -> diagnosis field,
// 'checkup' -> the Medical Examination form filled from the profile.
async function openMyPatient(recordId, focus) {
    if (!recordId) return;
    profileReturnTab = 'mypatients';
    await reloadProfileFromServer(recordId);
    if (currentProfileId !== recordId) return;
    if (focus === 'checkup') { await switchTabFromProfile('checkup'); return; }
    const field = document.getElementById(focus === 'vitals' ? 'viewBP' : focus === 'diagnosis' ? 'viewDiagnosis' : '');
    if (field) {
        field.scrollIntoView({ block: 'center' });
        field.focus({ preventScroll: true });
    }
}

// ======================================================================
// TIME IN RECORDS (Admin)
// Every doctor/nurse Time in / Time out, and the automatic Outs (signing
// out, deactivation, room change), shown as sessions with hours.
// ======================================================================
let dutyLogData = null;

function manilaDay(offsetDays) {
    const d = new Date(Date.now() + (offsetDays || 0) * 86400000);
    return d.toLocaleDateString('en-CA', { timeZone: 'Asia/Manila' });
}

function setDutyRange(kind) {
    const from = document.getElementById('dutyFrom');
    const to = document.getElementById('dutyTo');
    if (!from || !to) return;
    to.value = manilaDay(0);
    if (kind === 'week') from.value = manilaDay(-6);
    else if (kind === 'month') from.value = to.value.substring(0, 8) + '01';
    else from.value = to.value;
    loadDutyLog();
}

function showDutyFor(userId) {
    const select = document.getElementById('dutyUser');
    if (select) select.value = String(userId);
    if (!document.getElementById('dutyFrom').value) setDutyRange('week');
    else loadDutyLog();
    document.getElementById('dutyLogCard').scrollIntoView({ behavior: 'smooth', block: 'start' });
}

// Fills the Staff filter from the accounts list (doctors and nurses only).
function syncDutyUserOptions() {
    const select = document.getElementById('dutyUser');
    if (!select) return;
    const keep = select.value;
    const people = staffUsersCache.filter(u => isClinicianRole(u.role));
    select.innerHTML = '<option value="">All doctors &amp; nurses</option>' + people.map(u =>
        `<option value="${u.id}">${escapeHtml(u.fullName || u.username)} (${escapeHtml(u.role)})</option>`).join('');
    if (people.some(u => String(u.id) === keep)) select.value = keep;
}

function formatDutyMinutes(min) {
    const h = Math.floor(min / 60), m = min % 60;
    return h ? `${h}h ${String(m).padStart(2, '0')}m` : `${m}m`;
}

function formatDutyStamp(ts) {
    if (!ts) return '';
    return new Date(ts).toLocaleString('en-PH', { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' });
}

async function loadDutyLog() {
    const body = document.getElementById('dutyLogBody');
    const from = document.getElementById('dutyFrom').value;
    const to = document.getElementById('dutyTo').value;
    const user = document.getElementById('dutyUser').value;
    if (!from || !to) return;
    syncDutyUserOptions();
    const qs = new URLSearchParams({ from, to });
    if (user) qs.set('userId', user);
    try {
        const res = await fetch(`/api/auth/duty-log?${qs}`, { cache: 'no-store' });
        const data = await res.json().catch(() => ({}));
        if (!res.ok) {
            body.innerHTML = `<tr><td colspan="7" class="mp-empty" style="color:var(--danger);">${escapeHtml(data.error || 'Could not load the records.')}</td></tr>`;
            return;
        }
        dutyLogData = data;
        document.getElementById('dutyCsvBtn').disabled = !data.sessions.length;
        document.getElementById('dutyTotals').innerHTML = data.totals.length
            ? data.totals.map(t => `<span class="duty-total">
                    <strong>${escapeHtml(t.fullName || t.username)}</strong> ${escapeHtml(t.role)}
                    · ${formatDutyMinutes(t.minutes)} · ${t.sessions} time${t.sessions === 1 ? '' : 's'} in
                    ${t.stillIn ? '<em class="duty-in">In now</em>' : ''}</span>`).join('')
            : '';
        body.innerHTML = data.sessions.length
            ? data.sessions.map(s => `
                <tr>
                    <td>${escapeHtml(s.fullName || s.username)}</td>
                    <td>${escapeHtml(s.role)}</td>
                    <td>${escapeHtml(s.room || '-')}</td>
                    <td>${s.timeIn ? escapeHtml(formatDutyStamp(s.timeIn)) : '<span class="mp-muted">before this range</span>'}</td>
                    <td>${s.timeOut ? escapeHtml(formatDutyStamp(s.timeOut)) : s.stillIn ? '<em class="duty-in">Still In</em>' : '<span class="mp-muted">-</span>'}</td>
                    <td>${formatDutyMinutes(s.minutes)}</td>
                    <td>${escapeHtml(s.outReason || (s.stillIn ? '' : '-'))}${s.outBy && s.outBy !== s.username ? ` <span class="mp-muted">by ${escapeHtml(s.outBy)}</span>` : ''}</td>
                </tr>`).join('')
            : `<tr><td colspan="7" class="mp-empty">No Time in records for these dates.</td></tr>`;
    } catch (err) {
        console.error(err);
        body.innerHTML = `<tr><td colspan="7" class="mp-empty" style="color:var(--danger);">Could not reach the server.</td></tr>`;
    }
}

function downloadDutyCsv() {
    if (!dutyLogData || !dutyLogData.sessions.length) return;
    const cell = v => {
        let text = v == null ? '' : String(v);
        if (/^[=+\-@]/.test(text)) text = "'" + text;   // no spreadsheet formulas
        return `"${text.replace(/"/g, '""')}"`;
    };
    const rows = [['Name', 'Username', 'Role', 'Room', 'Time in', 'Time out', 'Minutes', 'How it ended']]
        .concat(dutyLogData.sessions.map(s => [s.fullName || '', s.username, s.role, s.room || '',
            s.timeIn ? formatDutyStamp(s.timeIn) : 'before range', s.timeOut ? formatDutyStamp(s.timeOut) : (s.stillIn ? 'Still In' : ''),
            s.minutes, s.outReason || '']));
    const blob = new Blob(['﻿' + rows.map(r => r.map(cell).join(',')).join('\r\n')], { type: 'text/csv;charset=utf-8' });
    const a = document.createElement('a');
    a.href = URL.createObjectURL(blob);
    a.download = `time-in-records_${dutyLogData.from}_to_${dutyLogData.to}.csv`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(a.href), 1000);
}

// ======================================================================
// MEDICINES (inventory and dispensing)
// Admin, Nurse and Doctor see stock and dispense to a patient. Admin and
// Nurse add medicines and receive stock. Only the Admin adjusts, disposes
// or reverses entries (with a reason). The server enforces all of it and
// keeps every change in an append-only ledger.
// ======================================================================
let invMedicines = [];
let invCurrent = null;          // the open medicine's detail
let invPendingPatient = null;   // record id to preselect (from a patient profile)

const INV_TYPE_TEXT = { RECEIVE: 'Received', DISPENSE: 'Dispensed', ADJUST: 'Adjusted', DISPOSE: 'Disposed', REVERSAL: 'Reversal' };
function invCanManage() { return currentUser && ['Admin', 'Nurse'].includes(currentUser.role); }
function invIsAdmin() { return currentUser && currentUser.role === 'Admin'; }
function invNewRequestId() { return (crypto.randomUUID && crypto.randomUUID()) || ([1e7] + -1e3 + -4e3 + -8e3 + -1e11).replace(/[018]/g, c => (c ^ crypto.getRandomValues(new Uint8Array(1))[0] & 15 >> c / 4).toString(16)); }
function invLabel(m) { return [m.name, m.strength, m.form].filter(Boolean).join(' '); }
function invDate(d) { return d ? formatLongDate(d) : '-'; }

async function invFetch(url, options) {
    const res = await fetch(url, options);
    const data = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(data.error || 'The server could not do that. Try again.');
    return data;
}
function invPost(url, body) {
    return invFetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
}

async function loadMedicines() {
    const body = document.getElementById('invBody');
    const add = document.getElementById('invAddBtn');
    if (add) add.hidden = !invCanManage();
    const q = document.getElementById('invSearch').value.trim();
    const inactive = document.getElementById('invShowInactive').checked;
    try {
        const data = await invFetch(`/api/inventory/medicines?q=${encodeURIComponent(q)}&includeInactive=${inactive}`);
        invMedicines = data.medicines;
        const s = data.summary;
        document.getElementById('invSummary').innerHTML = `
            <span class="inv-chip"><strong>${s.medicines}</strong> medicines</span>
            <span class="inv-chip ${s.outOfStock ? 'is-bad' : ''}"><strong>${s.outOfStock}</strong> out of stock</span>
            <span class="inv-chip ${s.lowStock ? 'is-warn' : ''}"><strong>${s.lowStock}</strong> low stock</span>
            <span class="inv-chip ${s.nearExpiry ? 'is-warn' : ''}"><strong>${s.nearExpiry}</strong> expiring within ${data.nearExpiryDays} days</span>
            <span class="inv-chip ${s.expired ? 'is-bad' : ''}"><strong>${s.expired}</strong> with expired stock to dispose</span>`;
        const status = m => ({
            out: '<span class="inv-status is-bad">Out of stock</span>',
            low: '<span class="inv-status is-warn">Low stock</span>',
            ok: '<span class="inv-status is-ok">In stock</span>',
            inactive: '<span class="inv-status">Turned off</span>'
        })[m.status] + (m.nearExpiryQty ? ` <span class="inv-status is-warn">${m.nearExpiryQty} expiring soon</span>` : '')
          + (m.expiredOnHand ? ` <span class="inv-status is-bad">${m.expiredOnHand} expired</span>` : '');
        body.innerHTML = invMedicines.length
            ? invMedicines.map(m => `
                <tr>
                    <td><strong>${escapeHtml(invLabel(m))}</strong>${m.brand ? `<br><span class="mp-muted">${escapeHtml(m.brand)}</span>` : ''}</td>
                    <td><strong>${m.onHand}</strong> ${escapeHtml(m.unit)}${m.onHand === 1 ? '' : 's'}</td>
                    <td>${invDate(m.nearestExpiry)}</td>
                    <td>${m.reorderLevel}</td>
                    <td>${status(m)}</td>
                    <td><button type="button" class="user-action-btn reset" onclick="openMedicine(${m.id})">Open</button></td>
                </tr>`).join('')
            : `<tr><td colspan="6" class="mp-empty">${q ? 'No medicine matches that search.' : 'No medicines yet. Add the medicines the health center stocks.'}</td></tr>`;
    } catch (err) {
        console.error(err);
        body.innerHTML = `<tr><td colspan="6" class="mp-empty" style="color:var(--danger);">${escapeHtml(err.message)}</td></tr>`;
    }
}

let invSearchTimer = null;
document.addEventListener('DOMContentLoaded', () => {
    const search = document.getElementById('invSearch');
    if (search) search.addEventListener('input', () => { clearTimeout(invSearchTimer); invSearchTimer = setTimeout(loadMedicines, 250); });
    const inactive = document.getElementById('invShowInactive');
    if (inactive) inactive.addEventListener('change', loadMedicines);
});

function toggleAddMedicine(show, med) {
    const form = document.getElementById('invAddForm');
    form.hidden = !show;
    if (!show) return;
    form.reset();
    document.getElementById('invEditId').value = med ? med.id : '';
    document.getElementById('invFormTitle').textContent = med ? `Edit ${invLabel(med)}` : 'New medicine';
    document.getElementById('invActiveWrap').hidden = !med;
    if (med) {
        document.getElementById('invName').value = med.name;
        document.getElementById('invBrand').value = med.brand || '';
        document.getElementById('invForm').value = med.form;
        document.getElementById('invStrength').value = med.strength || '';
        document.getElementById('invUnit').value = med.unit;
        document.getElementById('invReorder').value = med.reorderLevel;
        document.getElementById('invActive').checked = med.isActive;
    }
    document.getElementById('invListCard').scrollIntoView({ block: 'start' });
    document.getElementById('invName').focus();
}

async function saveMedicine(form) {
    const id = document.getElementById('invEditId').value;
    const body = {
        name: document.getElementById('invName').value.trim(),
        brand: document.getElementById('invBrand').value.trim(),
        form: document.getElementById('invForm').value.trim(),
        strength: document.getElementById('invStrength').value.trim(),
        unit: document.getElementById('invUnit').value.trim(),
        reorderLevel: parseInt(document.getElementById('invReorder').value, 10) || 0,
        isActive: id ? document.getElementById('invActive').checked : true
    };
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            const saved = await invFetch(id ? `/api/inventory/medicines/${id}` : '/api/inventory/medicines', {
                method: id ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
            });
            notify(`${invLabel(saved)} saved.`, 'success');
            toggleAddMedicine(false);
            await loadMedicines();
            if (id) await openMedicine(saved.id);
        } catch (err) { notify(err.message, 'error'); }
    });
}

function editMedicine() { if (invCurrent) toggleAddMedicine(true, invCurrent.medicine); }
function closeMedicine() { invCurrent = null; document.getElementById('invDetail').hidden = true; }

async function invLoadPatients() {
    const select = document.getElementById('invPatient');
    const keep = invPendingPatient || select.value;
    try {
        const records = await invFetch(`/api/records?date=${manilaDay(0)}`);
        // An older visit opened from a profile is added to the list.
        if (keep && !records.some(r => String(r.id) === String(keep))) {
            try { records.unshift(await invFetch(`/api/records/${keep}`)); } catch { /* not found */ }
        }
        select.innerHTML = '<option value="">Choose the patient…</option>' + records.map(r =>
            `<option value="${r.id}">${escapeHtml(r.queueNum || '')} ${escapeHtml([r.lastName, r.firstName].filter(Boolean).join(', '))}${r.serviceDate && String(r.serviceDate).substring(0, 10) !== manilaDay(0) ? ` (${escapeHtml(formatLongDate(r.serviceDate))})` : ''}</option>`).join('');
        if (keep) select.value = String(keep);
    } catch (err) {
        select.innerHTML = '<option value="">Could not load patients</option>';
    }
    invPendingPatient = null;
}

async function openMedicine(id) {
    const panel = document.getElementById('invDetail');
    try {
        invCurrent = await invFetch(`/api/inventory/medicines/${id}`);
    } catch (err) { notify(err.message, 'error'); return; }
    const m = invCurrent.medicine;
    const summary = invMedicines.find(x => x.id === id);
    document.getElementById('invDetailTitle').textContent = invLabel(m);
    document.getElementById('invDetailSub').textContent =
        `${summary ? summary.onHand : '?'} ${m.unit}(s) usable · alert at ${m.reorderLevel}${m.brand ? ' · ' + m.brand : ''}${m.isActive ? '' : ' · turned off'}`;
    document.getElementById('invEditBtn').hidden = !invCanManage();
    document.getElementById('invReceiveForm').hidden = !invCanManage() || !m.isActive;
    document.getElementById('invDispenseForm').hidden = !m.isActive;
    await invLoadPatients();

    const admin = invIsAdmin();
    document.getElementById('invBatches').innerHTML = invCurrent.batches.length
        ? invCurrent.batches.map(b => `
            <tr class="${b.quantityOnHand === 0 ? 'inv-empty-row' : ''}">
                <td>${escapeHtml(b.lotNo)}</td>
                <td>${invDate(b.expiryDate)} ${b.expired ? '<span class="inv-status is-bad">Expired</span>' : b.nearExpiry ? '<span class="inv-status is-warn">Soon</span>' : ''}</td>
                <td><strong>${b.quantityOnHand}</strong></td>
                <td>${escapeHtml(b.source || '-')}</td>
                <td>${invDate(b.receivedDate)}</td>
                <td>${admin ? `<button type="button" class="user-action-btn reset" onclick="adjustBatch(${b.id}, '${escapeAttr(b.lotNo)}', ${b.quantityOnHand}, false)">Adjust count</button>
                    ${b.quantityOnHand > 0 ? `<button type="button" class="user-action-btn toggle" onclick="adjustBatch(${b.id}, '${escapeAttr(b.lotNo)}', ${b.quantityOnHand}, true)">Dispose</button>` : ''}` : ''}</td>
            </tr>`).join('')
        : '<tr><td colspan="6" class="mp-empty">No stock received yet.</td></tr>';

    document.getElementById('invHistory').innerHTML = invCurrent.transactions.length
        ? invCurrent.transactions.map(t => `
            <tr class="${t.reversed ? 'inv-reversed' : ''}">
                <td>${escapeHtml(formatDutyStamp(t.at))}</td>
                <td>${escapeHtml(INV_TYPE_TEXT[t.type] || t.type)}${t.reversed ? ' <span class="inv-status">reversed</span>' : ''}</td>
                <td>${escapeHtml(t.lotNo)}</td>
                <td class="${t.quantityChange < 0 ? 'inv-neg' : 'inv-pos'}">${t.quantityChange > 0 ? '+' : ''}${t.quantityChange}</td>
                <td>${t.balanceAfter}</td>
                <td>${[t.patient ? `${escapeHtml(t.patientTicket || '')} ${escapeHtml(t.patient)}` : '',
                       t.note ? `<span class="mp-muted">${escapeHtml(t.note)}</span>` : '',
                       t.reason && t.type !== 'DISPENSE' ? `<span class="mp-muted">${escapeHtml(t.reason)}</span>` : ''].filter(Boolean).join('<br>')}</td>
                <td>${escapeHtml(t.by || '')}</td>
                <td>${admin && !t.reversed && t.type !== 'REVERSAL' ? `<button type="button" class="user-action-btn toggle" onclick="reverseEntry(${t.id})">Reverse</button>` : ''}</td>
            </tr>`).join('')
        : '<tr><td colspan="8" class="mp-empty">No entries yet.</td></tr>';

    panel.hidden = false;
    panel.scrollIntoView({ behavior: 'smooth', block: 'start' });
}

async function receiveMedicine(form) {
    if (!invCurrent) return;
    const m = invCurrent.medicine;
    const qty = parseInt(document.getElementById('invReceiveQty').value, 10);
    const body = {
        lotNo: document.getElementById('invLot').value.trim(),
        expiryDate: document.getElementById('invExpiry').value,
        quantity: qty,
        source: document.getElementById('invSource').value.trim(),
        requestId: invNewRequestId()
    };
    const ok = await askConfirm({
        title: 'Receive stock?',
        message: `Add ${qty} ${m.unit}(s) of ${invLabel(m)}, lot ${body.lotNo}, expiring ${formatLongDate(body.expiryDate)}.`,
        confirmLabel: 'Receive'
    });
    if (!ok) return;
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invPost(`/api/inventory/medicines/${m.id}/receive`, body);
            notify(`Received ${qty} ${m.unit}(s) of ${invLabel(m)}.`, 'success');
            form.reset();
            await loadMedicines();
            await openMedicine(m.id);
        } catch (err) { notify(err.message, 'error'); }
    });
}

async function dispenseMedicine(form) {
    if (!invCurrent) return;
    const m = invCurrent.medicine;
    const select = document.getElementById('invPatient');
    const qty = parseInt(document.getElementById('invDispenseQty').value, 10);
    const patientName = select.options[select.selectedIndex] ? select.options[select.selectedIndex].text.trim() : '';
    const ok = await askConfirm({
        title: 'Dispense medicine?',
        message: `Give ${qty} ${m.unit}(s) of ${invLabel(m)} to ${patientName}. This is recorded under your name.`,
        confirmLabel: 'Dispense'
    });
    if (!ok) return;
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invPost(`/api/inventory/medicines/${m.id}/dispense`, {
                quantity: qty, patientRecordId: parseInt(select.value, 10),
                note: document.getElementById('invDispenseNote').value.trim(), requestId: invNewRequestId()
            });
            notify(`Dispensed ${qty} ${m.unit}(s) of ${invLabel(m)} to ${patientName}.`, 'success');
            document.getElementById('invDispenseQty').value = '';
            document.getElementById('invDispenseNote').value = '';
            await loadMedicines();
            await openMedicine(m.id);
        } catch (err) { notify(err.message, 'error'); }
    });
}

async function adjustBatch(batchId, lotNo, onHand, dispose) {
    const m = invCurrent.medicine;
    const result = await askConfirm({
        title: dispose ? `Dispose of lot ${lotNo}?` : `Adjust the count of lot ${lotNo}`,
        message: dispose
            ? `Removes stock from the inventory (expired, damaged, recalled). ${onHand} on hand now.`
            : `Use after a physical count. ${onHand} on hand now. Enter the change: for example -2 if 2 are missing, 3 if 3 more were found.`,
        input: { label: dispose ? `How many ${m.unit}(s) to dispose` : 'Change (+ or -)', type: 'number', value: dispose ? String(onHand) : '', minLength: 1, tooShort: 'Enter a number.' },
        reasons: dispose ? ['Expired', 'Damaged', 'Recalled'] : ['Physical count', 'Found', 'Missing'],
        reasonRequired: true,
        confirmLabel: dispose ? 'Dispose' : 'Save adjustment',
        danger: dispose
    });
    if (!result) return;
    let change = parseInt(result.value, 10);
    if (!change) { notify('Enter a number other than 0.', 'error'); return; }
    if (dispose) change = -Math.abs(change);
    try {
        await invPost(`/api/inventory/batches/${batchId}/adjust`, {
            quantityChange: change, type: dispose ? 'DISPOSE' : 'ADJUST', reason: result.reason, requestId: invNewRequestId()
        });
        notify(dispose ? `Disposed of ${-change} from lot ${lotNo}.` : `Lot ${lotNo} adjusted by ${change > 0 ? '+' : ''}${change}.`, 'success');
        await loadMedicines();
        await openMedicine(m.id);
    } catch (err) { notify(err.message, 'error'); }
}

async function reverseEntry(entryId) {
    const result = await askConfirm({
        title: 'Reverse this entry?',
        message: 'Adds an opposite entry that cancels it. The original stays in the history. Each entry can be reversed once.',
        reasons: ['Wrong quantity', 'Wrong medicine or lot', 'Wrong patient'],
        reasonRequired: true,
        confirmLabel: 'Reverse',
        danger: true
    });
    if (!result) return;
    try {
        await invPost(`/api/inventory/transactions/${entryId}/reverse`, { reason: result.reason });
        notify('Entry reversed.', 'success');
        await loadMedicines();
        await openMedicine(invCurrent.medicine.id);
    } catch (err) { notify(err.message, 'error'); }
}

// From a patient profile: open Medicines with this patient ready to receive.
function dispenseForProfile() {
    if (!currentProfileId) return;
    invPendingPatient = currentProfileId;
    switchTab('medicines');
    notify('Open the medicine to give, then press Dispense. The patient is already chosen.', 'info');
}

// Profile: what this visit was given.
async function loadProfileDispensed(recordId) {
    const box = document.getElementById('profileDispensed');
    if (!box) return;
    try {
        const rows = await invFetch(`/api/inventory/dispensed?patientRecordId=${recordId}`);
        if (currentProfileId !== recordId) return;
        const given = rows.filter(r => r.type === 'DISPENSE' && !r.reversed);
        box.innerHTML = given.length
            ? '<ul class="inv-given">' + given.map(r => `<li><strong>${-r.quantityChange} ${escapeHtml(r.unit)}(s)</strong> ${escapeHtml([r.medicine, r.strength, r.form].filter(Boolean).join(' '))}${r.note ? ` <span class="mp-muted">· ${escapeHtml(r.note)}</span>` : ''} <span class="mp-muted">· ${escapeHtml(formatDutyStamp(r.at))} by ${escapeHtml(r.by || '')}</span></li>`).join('') + '</ul>'
            : '<p class="mp-muted" style="margin:0;">No medicine given on this visit.</p>';
    } catch { box.innerHTML = ''; }
}

// ======================================================================
// PRENATAL CARE
// Pregnancy registry with follow-up, and per-patient pregnancy records with
// prenatal visits. The system only stores what staff enter: EDD and age of
// gestation from the LMP are shown as a suggestion staff can use or ignore;
// "high risk" is always set by staff, with a written reason.
// ======================================================================
let pnPatient = null;        // last /api/maternal/patient response
let pnRecordId = null;       // the visit record the view was opened from
let pnEditingVisit = null;   // visit being corrected (object) or null

const PN_STATUS_TEXT = { ACTIVE: 'Active', DELIVERED: 'Delivered', ENDED: 'Ended', TRANSFERRED: 'Transferred' };
const PN_OUTCOMES = { DELIVERED: ['Live birth', 'Stillbirth'], ENDED: ['Pregnancy loss', 'Other'], TRANSFERRED: ['Transferred care', 'Moved away'] };

function pnAddDays(dateStr, days) {
    const d = new Date(dateStr + 'T00:00:00');
    d.setDate(d.getDate() + days);
    return d.toLocaleDateString('en-CA');
}
// Whole weeks and days from the LMP to a date (a suggestion only).
function pnGaFromLmp(lmp, onDate) {
    if (!lmp || !onDate) return null;
    const days = Math.round((new Date(onDate + 'T00:00:00') - new Date(lmp + 'T00:00:00')) / 86400000);
    if (days < 0 || days > 315) return null;
    return { weeks: Math.floor(days / 7), days: days % 7 };
}
function pnGaText(w, d) { return w == null ? '-' : `${w}w${d ? ' ' + d + 'd' : ''}`; }

async function loadPrenatalRegistry() {
    const body = document.getElementById('pnBody');
    const qs = new URLSearchParams({
        status: document.getElementById('pnStatus').value,
        highRisk: document.getElementById('pnHighRisk').checked,
        overdue: document.getElementById('pnOverdue').checked,
        q: document.getElementById('pnSearch').value.trim()
    });
    try {
        const data = await invFetch(`/api/maternal/registry?${qs}`);
        const s = data.summary;
        document.getElementById('pnSummary').innerHTML = `
            <span class="inv-chip"><strong>${s.active}</strong> active pregnancies</span>
            <span class="inv-chip ${s.highRisk ? 'is-warn' : ''}"><strong>${s.highRisk}</strong> marked high risk</span>
            <span class="inv-chip ${s.overdue ? 'is-bad' : ''}"><strong>${s.overdue}</strong> follow-up overdue</span>
            <span class="inv-chip"><strong>${s.dueWithin30Days}</strong> EDD within 30 days</span>`;
        body.innerHTML = data.rows.length
            ? data.rows.map(r => `
                <tr>
                    <td><strong>${escapeHtml(r.name)}</strong>${r.highRisk ? ' <span class="inv-status is-warn">High risk</span>' : ''}${r.status !== 'ACTIVE' ? ` <span class="inv-status">${escapeHtml(PN_STATUS_TEXT[r.status] || r.status)}${r.outcome ? ': ' + escapeHtml(r.outcome) : ''}</span>` : ''}
                        <br><span class="mp-muted">${r.age != null ? r.age + ' yrs · ' : ''}${escapeHtml(r.contact || '')}</span></td>
                    <td>G${r.gravida ?? '?'} P${r.para ?? '?'}</td>
                    <td>${invDate(r.edd)}</td>
                    <td>${r.lastVisit ? `${invDate(r.lastVisit)}<br><span class="mp-muted">AOG ${escapeHtml(r.lastGa || '-')}</span>` : '<span class="mp-muted">No visit yet</span>'}</td>
                    <td>${invDate(r.nextVisit)}${r.overdue ? `<br><span class="inv-status is-bad">${r.daysOverdue} day${r.daysOverdue === 1 ? '' : 's'} overdue</span>` : ''}</td>
                    <td>${r.visits}</td>
                    <td><button type="button" class="user-action-btn reset" onclick="openPrenatal(${r.recordId})">Open</button></td>
                </tr>`).join('')
            : '<tr><td colspan="7" class="mp-empty">No pregnancy records match.</td></tr>';
    } catch (err) {
        body.innerHTML = `<tr><td colspan="7" class="mp-empty" style="color:var(--danger);">${escapeHtml(err.message)}</td></tr>`;
    }
}

let pnSearchTimer = null;
document.addEventListener('DOMContentLoaded', () => {
    const search = document.getElementById('pnSearch');
    if (search) search.addEventListener('input', () => { clearTimeout(pnSearchTimer); pnSearchTimer = setTimeout(loadPrenatalRegistry, 250); });
    ['pnStatus', 'pnHighRisk', 'pnOverdue'].forEach(id => {
        const el = document.getElementById(id);
        if (el) el.addEventListener('change', loadPrenatalRegistry);
    });
});

function pnClose() { pnPatient = null; pnEditingVisit = null; document.getElementById('pnDetail').hidden = true; }
function pnOpenProfile() { if (pnRecordId) { profileReturnTab = 'records'; viewPatientRecord(pnRecordId); } }

// From a patient profile.
function prenatalForProfile() {
    if (!currentProfileId) return;
    const id = currentProfileId;
    switchTab('prenatal');
    openPrenatal(id);
}

async function openPrenatal(recordId) {
    try {
        pnPatient = await invFetch(`/api/maternal/patient?recordId=${recordId}`);
    } catch (err) { notify(err.message, 'error'); return; }
    pnRecordId = recordId;
    pnEditingVisit = null;
    pnRender();
    const panel = document.getElementById('pnDetail');
    panel.hidden = false;
    panel.scrollIntoView({ behavior: 'smooth', block: 'start' });
}

function pnEpisodeForm(ep) {
    const v = ep || {};
    return `
        <form class="inv-form" id="pnEpisodeForm" onsubmit="event.preventDefault(); pnSaveEpisode(${ep ? ep.id : 'null'}, this);">
            <h3 class="mp-sub">${ep ? 'Edit pregnancy details' : 'Start a prenatal record'}</h3>
            <div class="inv-grid">
                <div><label class="field-label" for="pnLmp">LMP (last menstrual period)</label>
                    <input id="pnLmp" class="form-input" type="date" value="${escapeAttr(v.lmp || '')}" oninput="pnEddHint()"></div>
                <div><label class="field-label" for="pnEdd">EDD (expected delivery)</label>
                    <input id="pnEdd" class="form-input" type="date" value="${escapeAttr(v.edd || '')}">
                    <p class="field-help" id="pnEddHint"></p></div>
                <div><label class="field-label" for="pnGravida">Gravida</label>
                    <input id="pnGravida" class="form-input" type="number" min="0" max="30" value="${v.gravida ?? ''}"></div>
                <div><label class="field-label" for="pnPara">Para</label>
                    <input id="pnPara" class="form-input" type="number" min="0" max="30" value="${v.para ?? ''}"></div>
            </div>
            <label class="field-label" for="pnHistory">Previous pregnancies / obstetric history (optional)</label>
            <textarea id="pnHistory" class="form-input pn-text" maxlength="1000" rows="2">${escapeHtml(v.obstetricHistory || '')}</textarea>
            <label class="inv-check" style="margin-top:10px;"><input type="checkbox" id="pnRisk" ${v.highRisk ? 'checked' : ''} onchange="document.getElementById('pnRiskWrap').hidden = !this.checked"> Mark as high risk (staff decision)</label>
            <div id="pnRiskWrap" ${v.highRisk ? '' : 'hidden'}>
                <label class="field-label" for="pnRiskNotes">Why (required when high risk)</label>
                <textarea id="pnRiskNotes" class="form-input pn-text" maxlength="1000" rows="2">${escapeHtml(v.riskNotes || '')}</textarea>
            </div>
            <div class="mp-actions">
                <button type="submit" class="btn btn-primary inv-btn">${ep ? 'Save details' : 'Start prenatal record'}</button>
                ${ep ? '<button type="button" class="btn outline-btn inv-btn" onclick="pnRender()">Cancel</button>' : ''}
            </div>
        </form>`;
}

function pnEddHint() {
    const lmp = document.getElementById('pnLmp').value;
    const hint = document.getElementById('pnEddHint');
    if (!hint) return;
    if (!lmp) { hint.innerHTML = ''; return; }
    const edd = pnAddDays(lmp, 280);
    hint.innerHTML = `LMP + 280 days = ${escapeHtml(formatLongDate(edd))}. <button type="button" class="link-btn" onclick="document.getElementById('pnEdd').value='${edd}'">Use this date</button> (check it, e.g. against an ultrasound).`;
}

function pnVisitForm(ep, visit) {
    const v = visit || {};
    const date = v.visitDate || manilaDay(0);
    return `
        <form class="inv-form" id="pnVisitForm" onsubmit="event.preventDefault(); pnSaveVisit(${ep.id}, ${visit ? visit.id : 'null'}, this);">
            <h3 class="mp-sub">${visit ? `Correct the visit of ${escapeHtml(formatLongDate(visit.visitDate))}` : 'Record a prenatal visit'}</h3>
            <div class="inv-grid">
                <div><label class="field-label" for="pnVDate">Visit date</label>
                    <input id="pnVDate" class="form-input" type="date" required value="${escapeAttr(date)}" max="${manilaDay(0)}" oninput="pnGaHint()"></div>
                <div><label class="field-label" for="pnGaW">AOG weeks</label>
                    <input id="pnGaW" class="form-input" type="number" min="0" max="45" value="${v.gaWeeks ?? ''}"></div>
                <div><label class="field-label" for="pnGaD">AOG days</label>
                    <input id="pnGaD" class="form-input" type="number" min="0" max="6" value="${v.gaDays ?? ''}">
                    <p class="field-help" id="pnGaHint"></p></div>
                <div><label class="field-label" for="pnBp">Blood pressure</label>
                    <input id="pnBp" class="form-input" maxlength="7" placeholder="110/70" value="${escapeAttr(v.bloodPressure || '')}"></div>
                <div><label class="field-label" for="pnWeight">Weight (kg)</label>
                    <input id="pnWeight" class="form-input" type="number" min="20" max="250" step="0.1" value="${v.weightKg ?? ''}"></div>
                <div><label class="field-label" for="pnFh">Fundal height (cm)</label>
                    <input id="pnFh" class="form-input" type="number" min="0" max="60" step="0.1" value="${v.fundalHeightCm ?? ''}"></div>
                <div><label class="field-label" for="pnFhr">Fetal heart rate (bpm)</label>
                    <input id="pnFhr" class="form-input" type="number" min="50" max="250" value="${v.fetalHeartRate ?? ''}"></div>
                <div><label class="field-label" for="pnNext">Next visit</label>
                    <input id="pnNext" class="form-input" type="date" value="${escapeAttr(v.nextVisitDate || '')}"></div>
            </div>
            <div class="inv-grid inv-grid-2">
                <div><label class="field-label" for="pnFindings">Findings / complaints</label>
                    <textarea id="pnFindings" class="form-input pn-text" maxlength="1000" rows="2">${escapeHtml(v.findings || '')}</textarea></div>
                <div><label class="field-label" for="pnCare">Care given (counseling, supplements, referral…)</label>
                    <textarea id="pnCare" class="form-input pn-text" maxlength="1000" rows="2">${escapeHtml(v.careGiven || '')}</textarea></div>
            </div>
            <div class="mp-actions">
                <button type="submit" class="btn btn-primary inv-btn">${visit ? 'Save correction' : 'Save visit'}</button>
                ${visit ? '<button type="button" class="btn outline-btn inv-btn" onclick="pnEditingVisit = null; pnRender()">Cancel</button>' : ''}
            </div>
        </form>`;
}

function pnGaHint() {
    const ep = pnActive();
    const hint = document.getElementById('pnGaHint');
    if (!ep || !hint) return;
    const ga = pnGaFromLmp(ep.lmp, document.getElementById('pnVDate').value);
    hint.innerHTML = ga
        ? `From LMP: ${ga.weeks}w ${ga.days}d. <button type="button" class="link-btn" onclick="document.getElementById('pnGaW').value=${ga.weeks}; document.getElementById('pnGaD').value=${ga.days};">Use</button>`
        : '';
}

function pnActive() { return pnPatient && pnPatient.episodes.find(e => e.status === 'ACTIVE'); }

function pnRender(mode) {
    const p = pnPatient.patient;
    const ep = pnActive();
    document.getElementById('pnDetailTitle').textContent = [p.lastName, [p.firstName, p.middleName].filter(Boolean).join(' ')].filter(Boolean).join(', ');
    document.getElementById('pnDetailSub').textContent =
        [p.age != null ? `${p.age} yrs` : '', p.bday ? `born ${formatLongDate(p.bday)}` : '', p.contact, p.address, `${p.visitCount} visit record${p.visitCount === 1 ? '' : 's'}`].filter(Boolean).join(' · ');

    let html = '';
    if (!ep) {
        html += `<p class="mp-empty-big">No active pregnancy record.</p>${pnEpisodeForm(null)}`;
    } else if (mode === 'edit') {
        html += pnEpisodeForm(ep);
    } else if (mode === 'close') {
        html += `
            <form class="inv-form" onsubmit="event.preventDefault(); pnCloseEpisode(${ep.id}, this);">
                <h3 class="mp-sub">Close this pregnancy record</h3>
                <div class="inv-grid">
                    <div><label class="field-label" for="pnCloseStatus">Result</label>
                        <select id="pnCloseStatus" class="form-input" onchange="pnOutcomeOptions()" required>
                            <option value="DELIVERED">Delivered</option><option value="ENDED">Pregnancy ended</option><option value="TRANSFERRED">Care transferred / moved</option>
                        </select></div>
                    <div><label class="field-label" for="pnOutcome">Outcome</label>
                        <select id="pnOutcome" class="form-input" required></select></div>
                    <div><label class="field-label" for="pnOutDate">Date</label>
                        <input id="pnOutDate" class="form-input" type="date" required max="${manilaDay(0)}" value="${manilaDay(0)}"></div>
                    <div><label class="field-label" for="pnPlace">Place (optional)</label>
                        <input id="pnPlace" class="form-input" maxlength="100"></div>
                    <div><label class="field-label" for="pnAttended">Attended by (optional)</label>
                        <input id="pnAttended" class="form-input" maxlength="100"></div>
                </div>
                <label class="field-label" for="pnOutNotes">Notes (optional)</label>
                <textarea id="pnOutNotes" class="form-input pn-text" maxlength="1000" rows="2"></textarea>
                <p class="field-help">After closing, the record can no longer be edited. Only the Admin can reopen it.</p>
                <div class="mp-actions">
                    <button type="submit" class="btn btn-primary inv-btn">Close record</button>
                    <button type="button" class="btn outline-btn inv-btn" onclick="pnRender()">Cancel</button>
                </div>
            </form>`;
    } else {
        const ga = pnGaFromLmp(ep.lmp, manilaDay(0));
        html += `
            <div class="pn-episode">
                <div class="pn-facts">
                    <div><dt>LMP</dt><dd>${invDate(ep.lmp)}</dd></div>
                    <div><dt>EDD</dt><dd>${invDate(ep.edd)}</dd></div>
                    <div><dt>From LMP today</dt><dd>${ga ? `${ga.weeks}w ${ga.days}d` : '-'}</dd></div>
                    <div><dt>G / P</dt><dd>G${ep.gravida ?? '?'} P${ep.para ?? '?'}</dd></div>
                    <div><dt>Risk</dt><dd>${ep.highRisk ? '<span class="inv-status is-warn">High risk</span>' : 'Not marked'}</dd></div>
                </div>
                ${ep.highRisk && ep.riskNotes ? `<p class="pn-note"><strong>Risk notes:</strong> ${escapeHtml(ep.riskNotes)}</p>` : ''}
                ${ep.obstetricHistory ? `<p class="pn-note"><strong>History:</strong> ${escapeHtml(ep.obstetricHistory)}</p>` : ''}
                <p class="mp-muted pn-meta">Started ${escapeHtml(formatDutyStamp(ep.createdAt))} by ${escapeHtml(ep.createdBy || '')} · last saved ${escapeHtml(formatDutyStamp(ep.updatedAt))} by ${escapeHtml(ep.updatedBy || '')}</p>
                <div class="mp-actions" style="margin-top:8px;">
                    <button type="button" class="btn outline-btn inv-btn" onclick="pnRender('edit')">Edit details</button>
                    <button type="button" class="btn outline-btn inv-btn" onclick="pnRender('close')">Close pregnancy record</button>
                </div>
            </div>
            ${pnVisitForm(ep, pnEditingVisit)}`;
    }

    pnPatient.episodes.forEach(e => {
        const closed = e.status !== 'ACTIVE';
        if (closed) {
            html += `<div class="pn-closed"><h3 class="mp-sub inv-sub">Earlier pregnancy · ${escapeHtml(PN_STATUS_TEXT[e.status])}${e.outcome ? ': ' + escapeHtml(e.outcome) : ''} (${invDate(e.outcomeDate)})</h3>
                <p class="mp-muted" style="margin:0 0 8px;">EDD ${invDate(e.edd)} · G${e.gravida ?? '?'} P${e.para ?? '?'}${e.outcomePlace ? ' · ' + escapeHtml(e.outcomePlace) : ''}${e.attendedBy ? ' · attended by ' + escapeHtml(e.attendedBy) : ''}
                ${invIsAdmin() ? ` · <button type="button" class="link-btn" onclick="pnReopen(${e.id})">Reopen (Admin)</button>` : ''}</p></div>`;
        } else {
            html += `<h3 class="mp-sub inv-sub">Prenatal visits</h3>`;
        }
        html += `<div class="table-responsive"><table class="patient-table">
            <thead><tr><th scope="col">Date</th><th scope="col">AOG</th><th scope="col">BP</th><th scope="col">Weight</th><th scope="col">Fundal ht.</th><th scope="col">FHR</th><th scope="col">Findings / care</th><th scope="col">Next visit</th><th scope="col">By</th><th scope="col"><span class="visually-hidden">Actions</span></th></tr></thead>
            <tbody>${e.visits.length ? e.visits.map(v => `
                <tr>
                    <td>${invDate(v.visitDate)}</td>
                    <td>${pnGaText(v.gaWeeks, v.gaDays)}</td>
                    <td>${escapeHtml(v.bloodPressure || '-')}</td>
                    <td>${v.weightKg != null ? v.weightKg + ' kg' : '-'}</td>
                    <td>${v.fundalHeightCm != null ? v.fundalHeightCm + ' cm' : '-'}</td>
                    <td>${v.fetalHeartRate ?? '-'}</td>
                    <td>${[v.findings, v.careGiven ? 'Care: ' + v.careGiven : ''].filter(Boolean).map(escapeHtml).join('<br>') || '-'}</td>
                    <td>${invDate(v.nextVisitDate)}</td>
                    <td>${escapeHtml(v.updatedBy || v.createdBy || '')}</td>
                    <td>${closed ? '' : `<button type="button" class="user-action-btn reset" onclick="pnEditVisit(${v.id})">Correct</button>`}</td>
                </tr>`).join('') : '<tr><td colspan="10" class="mp-empty">No visits recorded.</td></tr>'}</tbody></table></div>`;
    });

    document.getElementById('pnDetailBody').innerHTML = html;
    if (mode === 'close') pnOutcomeOptions();
    if (document.getElementById('pnLmp')) pnEddHint();
    if (document.getElementById('pnVDate')) pnGaHint();
}

function pnOutcomeOptions() {
    const status = document.getElementById('pnCloseStatus').value;
    document.getElementById('pnOutcome').innerHTML = PN_OUTCOMES[status].map(o => `<option value="${escapeAttr(o)}">${escapeHtml(o)}</option>`).join('');
}

function pnNum(id) { const v = document.getElementById(id).value; return v === '' ? null : Number(v); }
function pnVal(id) { return document.getElementById(id).value.trim(); }

async function pnSaveEpisode(id, form) {
    const ep = id ? pnActive() : null;
    const body = {
        recordId: pnRecordId, lmp: pnVal('pnLmp'), edd: pnVal('pnEdd'), gravida: pnNum('pnGravida'), para: pnNum('pnPara'),
        obstetricHistory: pnVal('pnHistory'), highRisk: document.getElementById('pnRisk').checked,
        riskNotes: document.getElementById('pnRisk').checked ? pnVal('pnRiskNotes') : '',
        expectedUpdatedAt: ep ? ep.updatedAt : null
    };
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invFetch(id ? `/api/maternal/episodes/${id}` : '/api/maternal/episodes', {
                method: id ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
            });
            notify(id ? 'Pregnancy details saved.' : 'Prenatal record started.', 'success');
            await openPrenatal(pnRecordId);
            loadPrenatalRegistry();
        } catch (err) { notify(err.message, 'error'); }
    });
}

function pnEditVisit(visitId) {
    const ep = pnActive();
    pnEditingVisit = ep && ep.visits.find(v => v.id === visitId) || null;
    pnRender();
    document.getElementById('pnVisitForm').scrollIntoView({ behavior: 'smooth', block: 'center' });
}

async function pnSaveVisit(episodeId, visitId, form) {
    const body = {
        visitDate: pnVal('pnVDate'), gaWeeks: pnNum('pnGaW'), gaDays: pnNum('pnGaD'), bloodPressure: pnVal('pnBp'),
        weightKg: pnNum('pnWeight'), fundalHeightCm: pnNum('pnFh'), fetalHeartRate: pnNum('pnFhr'),
        findings: pnVal('pnFindings'), careGiven: pnVal('pnCare'), nextVisitDate: pnVal('pnNext'),
        expectedUpdatedAt: pnEditingVisit ? pnEditingVisit.updatedAt : null
    };
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invFetch(visitId ? `/api/maternal/visits/${visitId}` : `/api/maternal/episodes/${episodeId}/visits`, {
                method: visitId ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
            });
            notify(visitId ? 'Visit corrected. The earlier version is kept in the history.' : 'Prenatal visit saved.', 'success');
            await openPrenatal(pnRecordId);
            loadPrenatalRegistry();
        } catch (err) { notify(err.message, 'error'); }
    });
}

async function pnCloseEpisode(id, form) {
    const body = {
        status: pnVal('pnCloseStatus'), outcome: pnVal('pnOutcome'), outcomeDate: pnVal('pnOutDate'),
        place: pnVal('pnPlace'), attendedBy: pnVal('pnAttended'), notes: pnVal('pnOutNotes')
    };
    const ok = await askConfirm({
        title: 'Close this pregnancy record?',
        message: `${PN_STATUS_TEXT[body.status]}: ${body.outcome}, ${formatLongDate(body.outcomeDate)}. The record can no longer be edited after this.`,
        confirmLabel: 'Close record'
    });
    if (!ok) return;
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invPost(`/api/maternal/episodes/${id}/close`, body);
            notify('Pregnancy record closed.', 'success');
            await openPrenatal(pnRecordId);
            loadPrenatalRegistry();
        } catch (err) { notify(err.message, 'error'); }
    });
}

async function pnReopen(id) {
    const result = await askConfirm({
        title: 'Reopen this pregnancy record?',
        message: 'Use only when it was closed by mistake. The closed version is kept in the history.',
        reasons: ['Closed by mistake', 'Wrong patient', 'Wrong outcome'],
        reasonRequired: true,
        confirmLabel: 'Reopen'
    });
    if (!result) return;
    try {
        await invPost(`/api/maternal/episodes/${id}/reopen`, { reason: result.reason });
        notify('Pregnancy record reopened.', 'success');
        await openPrenatal(pnRecordId);
        loadPrenatalRegistry();
    } catch (err) { notify(err.message, 'error'); }
}

// ======================================================================
// IMMUNIZATION & GROWTH
// Follow-up list (doses due/overdue), the Admin's vaccine list, and per-
// patient doses and growth measurements. No schedule is built in: the next
// due date is what staff enter with each dose.
// ======================================================================
let imVaccines = [];
let imPatient = null;
let imRecordId = null;
let imEditingDose = null;
let imEditingGrowth = null;

const IM_SITES = ['Left thigh', 'Right thigh', 'Left arm', 'Right arm', 'Oral', 'Intradermal (right arm)'];

async function loadImmunizationTab() {
    document.getElementById('imAddVaxBtn').hidden = !invIsAdmin();
    await Promise.all([loadImmunizationDue(), loadVaccineList()]);
}

async function loadImmunizationDue() {
    const body = document.getElementById('imDueBody');
    const qs = new URLSearchParams({ q: document.getElementById('imSearch').value.trim(), overdueOnly: document.getElementById('imOverdueOnly').checked });
    try {
        const data = await invFetch(`/api/immunization/due?${qs}`);
        const s = data.summary;
        document.getElementById('imSummary').innerHTML = `
            <span class="inv-chip ${s.overdue ? 'is-bad' : ''}"><strong>${s.overdue}</strong> dose${s.overdue === 1 ? '' : 's'} overdue</span>
            <span class="inv-chip ${s.dueSoon ? 'is-warn' : ''}"><strong>${s.dueSoon}</strong> due within ${s.dueSoonDays} days</span>`;
        body.innerHTML = data.items.length
            ? data.items.map(i => `
                <tr>
                    <td><strong>${escapeHtml(i.name)}</strong><br><span class="mp-muted">${escapeHtml(i.age || '')}${i.contact ? ' · ' + escapeHtml(i.contact) : ''}</span></td>
                    <td>${escapeHtml(i.vaccine)} dose ${i.doseDue} of ${i.dosesInSeries}</td>
                    <td>${invDate(i.dueDate)}${i.overdue ? `<br><span class="inv-status is-bad">${i.daysOverdue} day${i.daysOverdue === 1 ? '' : 's'} overdue</span>` : ''}</td>
                    <td>${invDate(i.lastGiven)}</td>
                    <td><button type="button" class="user-action-btn reset" onclick="openImmunization(${i.recordId})">Open</button></td>
                </tr>`).join('')
            : '<tr><td colspan="5" class="mp-empty">No doses due right now.</td></tr>';
    } catch (err) {
        body.innerHTML = `<tr><td colspan="5" class="mp-empty" style="color:var(--danger);">${escapeHtml(err.message)}</td></tr>`;
    }
}

async function loadVaccineList() {
    const body = document.getElementById('imVaxBody');
    try {
        imVaccines = await invFetch(`/api/immunization/vaccines?includeInactive=true`);
        const show = document.getElementById('imShowInactive').checked;
        const rows = imVaccines.filter(v => show || v.isActive);
        body.innerHTML = rows.length
            ? rows.map(v => `
                <tr>
                    <td><strong>${escapeHtml(v.name)}</strong></td>
                    <td>${v.dosesInSeries}</td>
                    <td>${escapeHtml(v.notes || '')}</td>
                    <td>${v.isActive ? '<span class="inv-status is-ok">In use</span>' : '<span class="inv-status">Turned off</span>'}</td>
                    <td>${invIsAdmin() ? `<button type="button" class="user-action-btn reset" onclick="imVaccineForm(${v.id})">Edit</button>` : ''}</td>
                </tr>`).join('')
            : `<tr><td colspan="5" class="mp-empty">${invIsAdmin() ? 'No vaccines yet. Add the vaccines the health center gives.' : 'No vaccines yet. Ask the Admin to add the vaccines the health center gives.'}</td></tr>`;
    } catch (err) {
        body.innerHTML = `<tr><td colspan="5" class="mp-empty" style="color:var(--danger);">${escapeHtml(err.message)}</td></tr>`;
    }
}

function imVaccineForm(id) {
    const v = id ? imVaccines.find(x => x.id === id) : null;
    document.getElementById('imVaxFormWrap').innerHTML = `
        <form class="inv-form" onsubmit="event.preventDefault(); imSaveVaccine(${id || 'null'}, this);">
            <h3 class="mp-sub">${v ? 'Edit ' + escapeHtml(v.name) : 'New vaccine'}</h3>
            <div class="inv-grid">
                <div><label class="field-label" for="imVaxName">Name (as the health center writes it)</label>
                    <input id="imVaxName" class="form-input" maxlength="60" required value="${escapeAttr(v ? v.name : '')}"></div>
                <div><label class="field-label" for="imVaxDoses">Doses in the series</label>
                    <input id="imVaxDoses" class="form-input" type="number" min="1" max="10" required value="${v ? v.dosesInSeries : 1}"></div>
            </div>
            <label class="field-label" for="imVaxNotes">Notes, e.g. the schedule the health center follows (optional)</label>
            <textarea id="imVaxNotes" class="form-input pn-text" maxlength="500" rows="2">${escapeHtml(v ? v.notes || '' : '')}</textarea>
            ${v ? `<label class="inv-check"><input type="checkbox" id="imVaxActive" ${v.isActive ? 'checked' : ''}> In use</label>` : ''}
            <div class="mp-actions">
                <button type="submit" class="btn btn-primary inv-btn">Save vaccine</button>
                <button type="button" class="btn outline-btn inv-btn" onclick="document.getElementById('imVaxFormWrap').innerHTML = ''">Cancel</button>
            </div>
        </form>`;
    document.getElementById('imVaxName').focus();
}

async function imSaveVaccine(id, form) {
    const body = {
        name: pnVal('imVaxName'), dosesInSeries: pnNum('imVaxDoses'), notes: pnVal('imVaxNotes'),
        isActive: id ? document.getElementById('imVaxActive').checked : true
    };
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invFetch(id ? `/api/immunization/vaccines/${id}` : '/api/immunization/vaccines', {
                method: id ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
            });
            notify(`${body.name} saved.`, 'success');
            document.getElementById('imVaxFormWrap').innerHTML = '';
            await loadVaccineList();
            if (imRecordId) await openImmunization(imRecordId, true);
        } catch (err) { notify(err.message, 'error'); }
    });
}

let imSearchTimer = null;
document.addEventListener('DOMContentLoaded', () => {
    const search = document.getElementById('imSearch');
    if (search) search.addEventListener('input', () => { clearTimeout(imSearchTimer); imSearchTimer = setTimeout(loadImmunizationDue, 250); });
    const overdue = document.getElementById('imOverdueOnly');
    if (overdue) overdue.addEventListener('change', loadImmunizationDue);
    const inactive = document.getElementById('imShowInactive');
    if (inactive) inactive.addEventListener('change', loadVaccineList);
});

function imClose() { imPatient = null; imRecordId = null; document.getElementById('imDetail').hidden = true; }
function imOpenProfile() { if (imRecordId) { profileReturnTab = 'records'; viewPatientRecord(imRecordId); } }

function immunizationForProfile() {
    if (!currentProfileId) return;
    const id = currentProfileId;
    switchTab('immunization');
    openImmunization(id);
}

async function openImmunization(recordId, keepScroll) {
    try {
        imPatient = await invFetch(`/api/immunization/patient?recordId=${recordId}`);
        if (!imVaccines.length) imVaccines = await invFetch('/api/immunization/vaccines?includeInactive=true');
    } catch (err) { notify(err.message, 'error'); return; }
    imRecordId = recordId;
    imEditingDose = null;
    imEditingGrowth = null;
    imRender();
    const panel = document.getElementById('imDetail');
    panel.hidden = false;
    if (!keepScroll) panel.scrollIntoView({ behavior: 'smooth', block: 'start' });
}

function imDoseOptions(vaccineId, selected) {
    const v = imVaccines.find(x => x.id === Number(vaccineId));
    if (!v) return '';
    return Array.from({ length: v.dosesInSeries }, (_, i) => i + 1)
        .map(n => `<option value="${n}" ${n === selected ? 'selected' : ''}>Dose ${n} of ${v.dosesInSeries}</option>`).join('');
}

function imVaccineChanged() {
    const vid = Number(document.getElementById('imVax').value);
    const s = imPatient.summary.find(x => x.vaccineId === vid);
    document.getElementById('imDose').innerHTML = imDoseOptions(vid, s && s.suggestedDose ? s.suggestedDose : 1);
}

function imRender() {
    const p = imPatient.patient;
    document.getElementById('imDetailTitle').textContent = [p.lastName, [p.firstName, p.middleName].filter(Boolean).join(' ')].filter(Boolean).join(', ');
    document.getElementById('imDetailSub').textContent = [p.age, p.bday ? `born ${formatLongDate(p.bday)}` : 'no birthday on record', p.gender, p.contact].filter(Boolean).join(' · ');

    const summary = imPatient.summary.length
        ? `<div class="im-summary">${imPatient.summary.map(s => `
            <div class="im-vax ${s.complete ? 'is-done' : s.overdue ? 'is-overdue' : ''}">
                <strong>${escapeHtml(s.vaccine)}</strong>
                <span>${s.dosesGiven.length} of ${s.dosesInSeries} dose${s.dosesInSeries === 1 ? '' : 's'}${s.dosesGiven.length ? ' (' + s.dosesGiven.join(', ') + ')' : ''}</span>
                <span class="mp-muted">${s.complete ? 'Series complete' : s.nextDue ? `Next due ${escapeHtml(formatLongDate(s.nextDue))}${s.overdue ? ' · overdue' : ''}` : s.dosesGiven.length ? 'No next date set' : 'Not started'}</span>
            </div>`).join('')}</div>`
        : '<p class="mp-muted">No vaccines in the list yet.</p>';

    const active = imVaccines.filter(v => v.isActive);
    const d = imEditingDose;
    // Default to what this child most likely needs: overdue, then due, then not complete.
    const open = imPatient.summary.filter(x => x.isActive && !x.complete);
    const pick = open.find(x => x.overdue) || open.find(x => x.nextDue) || open[0];
    const vaxId = d ? d.vaccineId : (pick ? pick.vaccineId : (active[0] ? active[0].id : null));
    const sugg = d ? d.doseNumber : ((imPatient.summary.find(s => s.vaccineId === vaxId) || {}).suggestedDose || 1);
    const doseForm = active.length || d ? `
        <form class="inv-form" id="imDoseForm" onsubmit="event.preventDefault(); imSaveDose(this);">
            <h3 class="mp-sub">${d ? `Correct ${escapeHtml(d.vaccine)} dose ${d.doseNumber}` : 'Record a dose given'}</h3>
            <div class="inv-grid">
                <div><label class="field-label" for="imVax">Vaccine</label>
                    <select id="imVax" class="form-input" onchange="imVaccineChanged()" required>
                        ${imVaccines.filter(v => v.isActive || (d && v.id === d.vaccineId)).map(v => `<option value="${v.id}" ${v.id === vaxId ? 'selected' : ''}>${escapeHtml(v.name)}</option>`).join('')}
                    </select></div>
                <div><label class="field-label" for="imDose">Dose</label>
                    <select id="imDose" class="form-input" required>${imDoseOptions(vaxId, sugg)}</select></div>
                <div><label class="field-label" for="imGiven">Date given</label>
                    <input id="imGiven" class="form-input" type="date" required max="${manilaDay(0)}" value="${escapeAttr(d ? d.dateGiven : manilaDay(0))}"></div>
                <div><label class="field-label" for="imLot">Lot no. (optional)</label>
                    <input id="imLot" class="form-input" maxlength="50" value="${escapeAttr(d ? d.lotNo || '' : '')}"></div>
                <div><label class="field-label" for="imSite">Site (optional)</label>
                    <input id="imSite" class="form-input" maxlength="30" list="imSiteList" value="${escapeAttr(d ? d.site || '' : '')}">
                    <datalist id="imSiteList">${IM_SITES.map(s => `<option value="${escapeAttr(s)}"></option>`).join('')}</datalist></div>
                <div><label class="field-label" for="imNext">Next dose due (optional)</label>
                    <input id="imNext" class="form-input" type="date" value="${escapeAttr(d ? d.nextDueDate || '' : '')}">
                    <p class="field-help">As the health center's schedule says. Leave empty for the last dose.</p></div>
            </div>
            <label class="field-label" for="imNotes">Notes (optional)</label>
            <input id="imNotes" class="form-input" maxlength="500" value="${escapeAttr(d ? d.notes || '' : '')}">
            <div class="mp-actions">
                <button type="submit" class="btn btn-primary inv-btn">${d ? 'Save correction' : 'Save dose'}</button>
                ${d ? '<button type="button" class="btn outline-btn inv-btn" onclick="imEditingDose = null; imRender()">Cancel</button>' : ''}
            </div>
        </form>` : `<p class="mp-muted">${invIsAdmin() ? 'Add vaccines to the vaccine list below first.' : 'Ask the Admin to add vaccines to the vaccine list first.'}</p>`;

    const doses = `<h3 class="mp-sub inv-sub">Doses given</h3>
        <div class="table-responsive"><table class="patient-table">
            <thead><tr><th scope="col">Date</th><th scope="col">Vaccine</th><th scope="col">Dose</th><th scope="col">Age</th><th scope="col">Lot / site</th><th scope="col">Next due</th><th scope="col">By</th><th scope="col"><span class="visually-hidden">Actions</span></th></tr></thead>
            <tbody>${imPatient.doses.length ? imPatient.doses.map(x => `
                <tr class="${x.isVoided ? 'inv-reversed' : ''}">
                    <td>${invDate(x.dateGiven)}</td>
                    <td>${escapeHtml(x.vaccine || '')}${x.isVoided ? ` <span class="inv-status">voided: ${escapeHtml(x.voidReason || '')}</span>` : ''}</td>
                    <td>${x.doseNumber} of ${x.dosesInSeries}</td>
                    <td>${escapeHtml(x.ageAtDose || '-')}</td>
                    <td>${[x.lotNo, x.site].filter(Boolean).map(escapeHtml).join(' · ') || '-'}${x.notes ? `<br><span class="mp-muted">${escapeHtml(x.notes)}</span>` : ''}</td>
                    <td>${invDate(x.nextDueDate)}</td>
                    <td>${escapeHtml(x.updatedBy || x.createdBy || '')}</td>
                    <td>${x.isVoided ? '' : `<button type="button" class="user-action-btn reset" onclick="imEditDose(${x.id})">Correct</button>
                        ${invIsAdmin() ? `<button type="button" class="user-action-btn toggle" onclick="imVoidDose(${x.id})">Void</button>` : ''}`}</td>
                </tr>`).join('') : '<tr><td colspan="8" class="mp-empty">No doses recorded.</td></tr>'}</tbody></table></div>`;

    const g = imEditingGrowth;
    const growthForm = `
        <form class="inv-form" id="imGrowthForm" onsubmit="event.preventDefault(); imSaveGrowth(this);">
            <h3 class="mp-sub">${g ? `Correct the measurement of ${escapeHtml(formatLongDate(g.measuredOn))}` : 'Record growth measurements'}</h3>
            <div class="inv-grid">
                <div><label class="field-label" for="imGDate">Date measured</label>
                    <input id="imGDate" class="form-input" type="date" required max="${manilaDay(0)}" value="${escapeAttr(g ? g.measuredOn : manilaDay(0))}"></div>
                <div><label class="field-label" for="imGWeight">Weight (kg)</label>
                    <input id="imGWeight" class="form-input" type="number" step="0.01" min="0.1" max="200" value="${g && g.weightKg != null ? g.weightKg : ''}"></div>
                <div><label class="field-label" for="imGHeight">Length / height (cm)</label>
                    <input id="imGHeight" class="form-input" type="number" step="0.1" min="20" max="220" value="${g && g.heightCm != null ? g.heightCm : ''}"></div>
                <div><label class="field-label" for="imGHead">Head circumference (cm)</label>
                    <input id="imGHead" class="form-input" type="number" step="0.1" min="20" max="70" value="${g && g.headCm != null ? g.headCm : ''}"></div>
                <div><label class="field-label" for="imGMuac">MUAC (cm)</label>
                    <input id="imGMuac" class="form-input" type="number" step="0.1" min="5" max="50" value="${g && g.muacCm != null ? g.muacCm : ''}"></div>
            </div>
            <label class="field-label" for="imGNotes">Notes (optional)</label>
            <input id="imGNotes" class="form-input" maxlength="500" value="${escapeAttr(g ? g.notes || '' : '')}">
            <div class="mp-actions">
                <button type="submit" class="btn btn-primary inv-btn">${g ? 'Save correction' : 'Save measurements'}</button>
                ${g ? '<button type="button" class="btn outline-btn inv-btn" onclick="imEditingGrowth = null; imRender()">Cancel</button>' : ''}
            </div>
        </form>`;

    const growth = `<h3 class="mp-sub inv-sub">Growth history</h3>
        <div class="table-responsive"><table class="patient-table">
            <thead><tr><th scope="col">Date</th><th scope="col">Age</th><th scope="col">Weight</th><th scope="col">Length / height</th><th scope="col">Head</th><th scope="col">MUAC</th><th scope="col">Notes</th><th scope="col"><span class="visually-hidden">Actions</span></th></tr></thead>
            <tbody>${imPatient.growth.length ? imPatient.growth.map(x => `
                <tr>
                    <td>${invDate(x.measuredOn)}</td>
                    <td>${escapeHtml(x.ageAtMeasurement || '-')}</td>
                    <td>${x.weightKg != null ? x.weightKg + ' kg' : '-'}</td>
                    <td>${x.heightCm != null ? x.heightCm + ' cm' : '-'}</td>
                    <td>${x.headCm != null ? x.headCm + ' cm' : '-'}</td>
                    <td>${x.muacCm != null ? x.muacCm + ' cm' : '-'}</td>
                    <td>${escapeHtml(x.notes || '')}</td>
                    <td><button type="button" class="user-action-btn reset" onclick="imEditGrowth(${x.id})">Correct</button></td>
                </tr>`).join('') : '<tr><td colspan="8" class="mp-empty">No measurements recorded.</td></tr>'}</tbody></table></div>`;

    document.getElementById('imDetailBody').innerHTML = summary + doseForm + doses + `<div style="margin-top:22px;"></div>` + growthForm + growth;
}

function imEditDose(id) {
    imEditingDose = imPatient.doses.find(x => x.id === id) || null;
    imRender();
    document.getElementById('imDoseForm').scrollIntoView({ behavior: 'smooth', block: 'center' });
}
function imEditGrowth(id) {
    imEditingGrowth = imPatient.growth.find(x => x.id === id) || null;
    imRender();
    document.getElementById('imGrowthForm').scrollIntoView({ behavior: 'smooth', block: 'center' });
}

async function imSaveDose(form) {
    const d = imEditingDose;
    const vaccine = imVaccines.find(v => v.id === Number(pnVal('imVax')));
    const body = {
        recordId: imRecordId, vaccineId: Number(pnVal('imVax')), doseNumber: Number(pnVal('imDose')), dateGiven: pnVal('imGiven'),
        lotNo: pnVal('imLot'), site: pnVal('imSite'), nextDueDate: pnVal('imNext'), notes: pnVal('imNotes'),
        expectedUpdatedAt: d ? d.updatedAt : null
    };
    if (!d) {
        const ok = await askConfirm({
            title: 'Save this dose?',
            message: `${vaccine ? vaccine.name : 'Vaccine'} dose ${body.doseNumber}, given ${formatLongDate(body.dateGiven)}${body.nextDueDate ? `, next due ${formatLongDate(body.nextDueDate)}` : ''}.`,
            confirmLabel: 'Save dose'
        });
        if (!ok) return;
    }
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invFetch(d ? `/api/immunization/doses/${d.id}` : '/api/immunization/doses', {
                method: d ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
            });
            notify(d ? 'Dose corrected. The earlier version is kept in the history.' : 'Dose saved.', 'success');
            await openImmunization(imRecordId, true);
            loadImmunizationDue();
        } catch (err) { notify(err.message, 'error'); }
    });
}

async function imVoidDose(id) {
    const result = await askConfirm({
        title: 'Void this dose?',
        message: 'Use only for a dose entered by mistake. It stays in the list, crossed out, with your reason.',
        reasons: ['Entered for the wrong patient', 'Entered twice', 'Wrong vaccine'],
        reasonRequired: true,
        confirmLabel: 'Void dose',
        danger: true
    });
    if (!result) return;
    try {
        await invPost(`/api/immunization/doses/${id}/void`, { reason: result.reason });
        notify('Dose voided.', 'success');
        await openImmunization(imRecordId, true);
        loadImmunizationDue();
    } catch (err) { notify(err.message, 'error'); }
}

async function imSaveGrowth(form) {
    const g = imEditingGrowth;
    const body = {
        recordId: imRecordId, measuredOn: pnVal('imGDate'), weightKg: pnNum('imGWeight'), heightCm: pnNum('imGHeight'),
        headCm: pnNum('imGHead'), muacCm: pnNum('imGMuac'), notes: pnVal('imGNotes'), expectedUpdatedAt: g ? g.updatedAt : null
    };
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invFetch(g ? `/api/immunization/growth/${g.id}` : '/api/immunization/growth', {
                method: g ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
            });
            notify(g ? 'Measurement corrected.' : 'Measurements saved.', 'success');
            await openImmunization(imRecordId, true);
        } catch (err) { notify(err.message, 'error'); }
    });
}

// ======================================================================
// NCD MONITORING (hypertension, diabetes)
// Monitoring is not a diagnosis: only a doctor's assessment confirms or
// rules out a condition. Readings are shown exactly as measured; the system
// never labels them.
// ======================================================================
let ncPatient = null;
let ncRecordId = null;
let ncEditingReading = null;
let ncEditingCondition = null;

const NC_CONDITION_TEXT = { HYPERTENSION: 'Hypertension', DIABETES: 'Diabetes' };
const NC_STATUS_TEXT = {
    MONITORING: 'Monitoring (not a diagnosis)', CONFIRMED: 'Confirmed by doctor', RULED_OUT: 'Ruled out by doctor', INACTIVE: 'Follow-up stopped'
};
const NC_STATUS_CLASS = { MONITORING: '', CONFIRMED: 'is-warn', RULED_OUT: 'is-ok', INACTIVE: '' };
const NC_REFERRAL_TEXT = { NONE: '-', REFERRED: 'Referred', SEEN: 'Seen at referral' };
const NC_CONTEXT_TEXT = { FASTING: 'fasting', RANDOM: 'random', POST_MEAL: 'after a meal' };

function ncNowLocal() {
    const d = new Date();
    const manila = new Date(d.toLocaleString('en-US', { timeZone: 'Asia/Manila' }));
    const p = n => String(n).padStart(2, '0');
    return `${manila.getFullYear()}-${p(manila.getMonth() + 1)}-${p(manila.getDate())}T${p(manila.getHours())}:${p(manila.getMinutes())}`;
}
function ncStamp(local) {
    if (!local) return '-';
    const d = new Date(local);
    return isNaN(d) ? local : d.toLocaleString('en-PH', { month: 'short', day: 'numeric', year: 'numeric', hour: 'numeric', minute: '2-digit' });
}
function ncIsDoctor() { return currentUser && currentUser.role === 'Doctor'; }

async function loadNcdRegistry() {
    const body = document.getElementById('ncBody');
    const qs = new URLSearchParams({
        condition: document.getElementById('ncCondition').value, status: document.getElementById('ncStatus').value,
        overdue: document.getElementById('ncOverdue').checked, q: document.getElementById('ncSearch').value.trim()
    });
    try {
        const data = await invFetch(`/api/ncd/registry?${qs}`);
        const s = data.summary;
        document.getElementById('ncSummary').innerHTML = `
            <span class="inv-chip"><strong>${s.hypertension}</strong> hypertension followed</span>
            <span class="inv-chip"><strong>${s.diabetes}</strong> diabetes followed</span>
            <span class="inv-chip"><strong>${s.confirmed}</strong> confirmed by doctor</span>
            <span class="inv-chip"><strong>${s.monitoringOnly}</strong> monitoring, not diagnosed</span>
            <span class="inv-chip ${s.overdue ? 'is-bad' : ''}"><strong>${s.overdue}</strong> follow-up overdue</span>
            <span class="inv-chip"><strong>${s.referred}</strong> referred</span>`;
        body.innerHTML = data.rows.length
            ? data.rows.map(r => `
                <tr>
                    <td><strong>${escapeHtml(r.name)}</strong><br><span class="mp-muted">${r.age != null ? r.age + ' yrs · ' : ''}${escapeHtml(r.contact || '')}</span></td>
                    <td>${escapeHtml(NC_CONDITION_TEXT[r.condition] || r.condition)}<br><span class="inv-status ${NC_STATUS_CLASS[r.status]}">${escapeHtml(NC_STATUS_TEXT[r.status])}</span></td>
                    <td>${r.lastBp ? `${escapeHtml(r.lastBp)}<br><span class="mp-muted">${escapeHtml(ncStamp(r.lastBpAt))}</span>` : '-'}</td>
                    <td>${r.lastGlucose ? `${escapeHtml(r.lastGlucose)}<br><span class="mp-muted">${escapeHtml(ncStamp(r.lastGlucoseAt))}</span>` : '-'}</td>
                    <td>${invDate(r.nextFollowUp)}${r.overdue ? `<br><span class="inv-status is-bad">${r.daysOverdue} day${r.daysOverdue === 1 ? '' : 's'} overdue</span>` : ''}</td>
                    <td>${escapeHtml(NC_REFERRAL_TEXT[r.referralStatus] || r.referralStatus)}</td>
                    <td><button type="button" class="user-action-btn reset" onclick="openNcd(${r.recordId})">Open</button></td>
                </tr>`).join('')
            : '<tr><td colspan="7" class="mp-empty">No patients match.</td></tr>';
    } catch (err) {
        body.innerHTML = `<tr><td colspan="7" class="mp-empty" style="color:var(--danger);">${escapeHtml(err.message)}</td></tr>`;
    }
}

let ncSearchTimer = null;
document.addEventListener('DOMContentLoaded', () => {
    const search = document.getElementById('ncSearch');
    if (search) search.addEventListener('input', () => { clearTimeout(ncSearchTimer); ncSearchTimer = setTimeout(loadNcdRegistry, 250); });
    ['ncCondition', 'ncStatus', 'ncOverdue'].forEach(id => {
        const el = document.getElementById(id);
        if (el) el.addEventListener('change', loadNcdRegistry);
    });
});

function ncClose() { ncPatient = null; ncRecordId = null; document.getElementById('ncDetail').hidden = true; }
function ncOpenProfile() { if (ncRecordId) { profileReturnTab = 'records'; viewPatientRecord(ncRecordId); } }

function ncdForProfile() {
    if (!currentProfileId) return;
    const id = currentProfileId;
    switchTab('ncd');
    openNcd(id);
}

async function openNcd(recordId, keepScroll) {
    try { ncPatient = await invFetch(`/api/ncd/patient?recordId=${recordId}`); }
    catch (err) { notify(err.message, 'error'); return; }
    ncRecordId = recordId;
    ncEditingReading = null;
    ncEditingCondition = null;
    ncRender();
    const panel = document.getElementById('ncDetail');
    panel.hidden = false;
    if (!keepScroll) panel.scrollIntoView({ behavior: 'smooth', block: 'start' });
}

function ncConditionCard(c) {
    if (ncEditingCondition === c.id) {
        return `
            <form class="inv-form nc-card" onsubmit="event.preventDefault(); ncSaveCondition(${c.id}, this);">
                <h3 class="mp-sub">${escapeHtml(NC_CONDITION_TEXT[c.condition])}: edit follow-up details</h3>
                <label class="field-label" for="ncHistory">Relevant history (optional)</label>
                <textarea id="ncHistory" class="form-input pn-text" maxlength="1000" rows="2">${escapeHtml(c.history || '')}</textarea>
                <label class="field-label" for="ncMeds">Current medicines, as reported/recorded (optional)</label>
                <textarea id="ncMeds" class="form-input pn-text" maxlength="1000" rows="2">${escapeHtml(c.currentMedicines || '')}</textarea>
                <div class="inv-grid">
                    <div><label class="field-label" for="ncNext">Next follow-up</label>
                        <input id="ncNext" class="form-input" type="date" min="${manilaDay(0)}" value="${escapeAttr(c.nextFollowUp || '')}"></div>
                    <div><label class="field-label" for="ncRef">Referral</label>
                        <select id="ncRef" class="form-input">
                            ${['NONE', 'REFERRED', 'SEEN'].map(v => `<option value="${v}" ${c.referralStatus === v ? 'selected' : ''}>${v === 'NONE' ? 'Not referred' : NC_REFERRAL_TEXT[v]}</option>`).join('')}
                        </select></div>
                </div>
                <label class="field-label" for="ncRefNote">Referred to / referral note (required when referred)</label>
                <input id="ncRefNote" class="form-input" maxlength="500" value="${escapeAttr(c.referralNote || '')}">
                <div class="mp-actions">
                    <button type="submit" class="btn btn-primary inv-btn">Save</button>
                    <button type="button" class="btn outline-btn inv-btn" onclick="ncEditingCondition = null; ncRender()">Cancel</button>
                </div>
            </form>`;
    }
    const stopped = c.status === 'INACTIVE';
    return `
        <div class="nc-card ${stopped ? 'is-stopped' : ''}">
            <div class="nc-card-head">
                <h3>${escapeHtml(NC_CONDITION_TEXT[c.condition])}</h3>
                <span class="inv-status ${NC_STATUS_CLASS[c.status]}">${escapeHtml(NC_STATUS_TEXT[c.status])}</span>
            </div>
            ${c.assessmentNote ? `<p class="pn-note"><strong>Doctor's assessment:</strong> ${escapeHtml(c.assessmentNote)} <span class="mp-muted">(${escapeHtml(c.assessedBy || '')}, ${escapeHtml(formatDutyStamp(c.assessedAt))})</span></p>` : ''}
            ${stopped ? `<p class="pn-note"><strong>Stopped:</strong> ${escapeHtml(c.inactiveReason || '')}</p>` : ''}
            <dl class="nc-facts">
                <div><dt>History</dt><dd>${escapeHtml(c.history || '-')}</dd></div>
                <div><dt>Current medicines (as recorded)</dt><dd>${escapeHtml(c.currentMedicines || '-')}</dd></div>
                <div><dt>Next follow-up</dt><dd>${invDate(c.nextFollowUp)}</dd></div>
                <div><dt>Referral</dt><dd>${escapeHtml(NC_REFERRAL_TEXT[c.referralStatus])}${c.referralNote ? ' · ' + escapeHtml(c.referralNote) : ''}</dd></div>
            </dl>
            <div class="mp-actions" style="margin-top:10px;">
                ${stopped
                    ? `<button type="button" class="btn outline-btn inv-btn" onclick="ncResume(${c.id})">Resume follow-up</button>`
                    : `<button type="button" class="btn outline-btn inv-btn" onclick="ncEditingCondition = ${c.id}; ncRender()">Edit details</button>
                       ${ncIsDoctor() ? `<button type="button" class="btn btn-primary inv-btn" onclick="ncAssess(${c.id}, '${c.status}')">Doctor's assessment</button>` : ''}
                       <button type="button" class="btn outline-btn inv-btn" onclick="ncStop(${c.id})">Stop follow-up</button>`}
            </div>
        </div>`;
}

function ncReadingForm() {
    const r = ncEditingReading;
    const kind = r ? r.kind : 'BP';
    return `
        <form class="inv-form" id="ncReadingForm" onsubmit="event.preventDefault(); ncSaveReading(this);">
            <h3 class="mp-sub">${r ? 'Correct a reading' : 'Record a reading'}</h3>
            <div class="nc-kind" role="radiogroup" aria-label="Reading">
                <label class="inv-check"><input type="radio" name="ncKind" value="BP" ${kind === 'BP' ? 'checked' : ''} onchange="ncKindChanged()"> Blood pressure</label>
                <label class="inv-check"><input type="radio" name="ncKind" value="GLUCOSE" ${kind === 'GLUCOSE' ? 'checked' : ''} onchange="ncKindChanged()"> Blood glucose</label>
            </div>
            <div class="inv-grid">
                <div><label class="field-label" for="ncAt">Date and time measured</label>
                    <input id="ncAt" class="form-input" type="datetime-local" required value="${escapeAttr(r ? r.measuredAt : ncNowLocal())}"></div>
                <div class="nc-bp"><label class="field-label" for="ncSys">Systolic (mmHg)</label>
                    <input id="ncSys" class="form-input" type="number" min="50" max="300" value="${r && r.systolic != null ? r.systolic : ''}"></div>
                <div class="nc-bp"><label class="field-label" for="ncDia">Diastolic (mmHg)</label>
                    <input id="ncDia" class="form-input" type="number" min="30" max="200" value="${r && r.diastolic != null ? r.diastolic : ''}"></div>
                <div class="nc-bp"><label class="field-label" for="ncPulse">Pulse (optional)</label>
                    <input id="ncPulse" class="form-input" type="number" min="20" max="250" value="${r && r.pulse != null ? r.pulse : ''}"></div>
                <div class="nc-glu"><label class="field-label" for="ncGlu">Glucose</label>
                    <input id="ncGlu" class="form-input" type="number" step="0.1" min="0.5" max="1000" value="${r && r.glucose != null ? r.glucose : ''}"></div>
                <div class="nc-glu"><label class="field-label" for="ncUnit">Unit</label>
                    <select id="ncUnit" class="form-input">${['mg/dL', 'mmol/L'].map(u => `<option ${r && r.glucoseUnit === u ? 'selected' : ''}>${u}</option>`).join('')}</select></div>
                <div class="nc-glu"><label class="field-label" for="ncCtx">Taken</label>
                    <select id="ncCtx" class="form-input">${Object.entries(NC_CONTEXT_TEXT).map(([k, t]) => `<option value="${k}" ${r && r.glucoseContext === k ? 'selected' : ''}>${t}</option>`).join('')}</select></div>
            </div>
            <label class="field-label" for="ncNotes">Notes (optional)</label>
            <input id="ncNotes" class="form-input" maxlength="500" value="${escapeAttr(r ? r.notes || '' : '')}">
            <div class="mp-actions">
                <button type="submit" class="btn btn-primary inv-btn">${r ? 'Save correction' : 'Save reading'}</button>
                ${r ? '<button type="button" class="btn outline-btn inv-btn" onclick="ncEditingReading = null; ncRender()">Cancel</button>' : ''}
            </div>
        </form>`;
}

function ncKindChanged() {
    const kind = document.querySelector('input[name="ncKind"]:checked').value;
    document.querySelectorAll('#ncReadingForm .nc-bp').forEach(el => { el.hidden = kind !== 'BP'; });
    document.querySelectorAll('#ncReadingForm .nc-glu').forEach(el => { el.hidden = kind !== 'GLUCOSE'; });
}

function ncRender() {
    const p = ncPatient.patient;
    document.getElementById('ncDetailTitle').textContent = [p.lastName, [p.firstName, p.middleName].filter(Boolean).join(' ')].filter(Boolean).join(', ');
    document.getElementById('ncDetailSub').textContent = [p.age != null ? `${p.age} yrs` : '', p.gender, p.contact, p.address].filter(Boolean).join(' · ');

    const followed = ncPatient.conditions.filter(c => c.status !== 'INACTIVE').map(c => c.condition);
    const canStart = ['HYPERTENSION', 'DIABETES'].filter(c => !followed.includes(c));
    let html = `<div class="nc-cards">${ncPatient.conditions.map(ncConditionCard).join('')}</div>`;
    if (canStart.length) {
        html += `
            <form class="inv-form" onsubmit="event.preventDefault(); ncStart(this);">
                <h3 class="mp-sub">Start NCD monitoring</h3>
                <p class="field-help" style="margin-top:0;">Starts as <strong>monitoring</strong>, which is not a diagnosis. A doctor records the assessment.</p>
                <div class="inv-grid">
                    <div><label class="field-label" for="ncNewCond">Condition</label>
                        <select id="ncNewCond" class="form-input">${canStart.map(c => `<option value="${c}">${NC_CONDITION_TEXT[c]}</option>`).join('')}</select></div>
                    <div><label class="field-label" for="ncNewNext">Next follow-up (optional)</label>
                        <input id="ncNewNext" class="form-input" type="date" min="${manilaDay(0)}"></div>
                </div>
                <label class="field-label" for="ncNewMeds">Current medicines, as reported (optional)</label>
                <input id="ncNewMeds" class="form-input" maxlength="1000">
                <div class="mp-actions"><button type="submit" class="btn btn-primary inv-btn">Start monitoring</button></div>
            </form>`;
    }

    html += ncReadingForm();
    html += `<h3 class="mp-sub inv-sub">Readings (newest first)</h3>
        <div class="table-responsive"><table class="patient-table">
            <thead><tr><th scope="col">Measured</th><th scope="col">Reading</th><th scope="col">Notes</th><th scope="col">By</th><th scope="col"><span class="visually-hidden">Actions</span></th></tr></thead>
            <tbody>${ncPatient.readings.length ? ncPatient.readings.map(r => `
                <tr class="${r.isVoided ? 'inv-reversed' : ''}">
                    <td>${escapeHtml(ncStamp(r.measuredAt))}</td>
                    <td>${r.kind === 'BP'
                        ? `BP <strong>${r.systolic}/${r.diastolic}</strong> mmHg${r.pulse != null ? ` · pulse ${r.pulse}` : ''}`
                        : `Glucose <strong>${r.glucose}</strong> ${escapeHtml(r.glucoseUnit)} · ${escapeHtml(NC_CONTEXT_TEXT[r.glucoseContext] || '')}`}
                        ${r.isVoided ? ` <span class="inv-status">voided: ${escapeHtml(r.voidReason || '')}</span>` : ''}</td>
                    <td>${escapeHtml(r.notes || '')}</td>
                    <td>${escapeHtml(r.updatedBy || r.createdBy || '')}</td>
                    <td>${r.isVoided ? '' : `<button type="button" class="user-action-btn reset" onclick="ncEditReading(${r.id})">Correct</button>
                        ${invIsAdmin() ? `<button type="button" class="user-action-btn toggle" onclick="ncVoidReading(${r.id})">Void</button>` : ''}`}</td>
                </tr>`).join('') : '<tr><td colspan="5" class="mp-empty">No readings yet.</td></tr>'}</tbody></table></div>`;

    document.getElementById('ncDetailBody').innerHTML = html;
    ncKindChanged();
}

function ncEditReading(id) {
    ncEditingReading = ncPatient.readings.find(r => r.id === id) || null;
    ncRender();
    document.getElementById('ncReadingForm').scrollIntoView({ behavior: 'smooth', block: 'center' });
}

async function ncAfterSave(message) {
    notify(message, 'success');
    await openNcd(ncRecordId, true);
    loadNcdRegistry();
}

async function ncStart(form) {
    const body = { recordId: ncRecordId, condition: pnVal('ncNewCond'), nextFollowUp: pnVal('ncNewNext'), currentMedicines: pnVal('ncNewMeds') };
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try { await invPost('/api/ncd/conditions', body); await ncAfterSave(`${NC_CONDITION_TEXT[body.condition]} monitoring started.`); }
        catch (err) { notify(err.message, 'error'); }
    });
}

async function ncSaveCondition(id, form) {
    const c = ncPatient.conditions.find(x => x.id === id);
    const body = {
        history: pnVal('ncHistory'), currentMedicines: pnVal('ncMeds'), nextFollowUp: pnVal('ncNext'),
        referralStatus: pnVal('ncRef'), referralNote: pnVal('ncRefNote'), expectedUpdatedAt: c ? c.updatedAt : null
    };
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invFetch(`/api/ncd/conditions/${id}`, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
            await ncAfterSave('Follow-up details saved.');
        } catch (err) { notify(err.message, 'error'); }
    });
}

async function ncAssess(id, current) {
    const choices = { CONFIRMED: 'Confirm the diagnosis', RULED_OUT: 'Rule it out', MONITORING: 'Back to monitoring (no diagnosis)' };
    const options = Object.keys(choices).filter(k => k !== current);
    const result = await askConfirm({
        title: "Doctor's assessment",
        message: 'Choose the assessment and write its basis (for example the readings or tests you relied on). This is recorded under your name.',
        reasons: options.map(k => choices[k]),
        reasonRequired: true,
        input: { label: 'Basis / note', maxLength: 1000, minLength: 3, tooShort: 'Write the basis of the assessment.' },
        confirmLabel: 'Save assessment'
    });
    if (!result) return;
    const status = options.find(k => choices[k] === result.reason);
    if (!status) { notify('Choose one of the listed assessments.', 'error'); return; }
    try {
        await invPost(`/api/ncd/conditions/${id}/assess`, { status, note: result.value.trim() });
        await ncAfterSave('Assessment saved.');
    } catch (err) { notify(err.message, 'error'); }
}

async function ncStop(id) {
    const result = await askConfirm({
        title: 'Stop follow-up?',
        message: 'The patient leaves the follow-up list. Their readings are kept, and follow-up can be resumed later.',
        reasons: ['Moved away', 'Followed at another facility', 'Patient declined', 'Died'],
        reasonRequired: true,
        confirmLabel: 'Stop follow-up'
    });
    if (!result) return;
    try { await invPost(`/api/ncd/conditions/${id}/stop`, { reason: result.reason }); await ncAfterSave('Follow-up stopped.'); }
    catch (err) { notify(err.message, 'error'); }
}

async function ncResume(id) {
    try { await invPost(`/api/ncd/conditions/${id}/resume`, {}); await ncAfterSave('Follow-up resumed.'); }
    catch (err) { notify(err.message, 'error'); }
}

async function ncSaveReading(form) {
    const r = ncEditingReading;
    const kind = document.querySelector('input[name="ncKind"]:checked').value;
    const body = { recordId: ncRecordId, measuredAt: pnVal('ncAt'), kind, notes: pnVal('ncNotes'), expectedUpdatedAt: r ? r.updatedAt : null };
    if (kind === 'BP') Object.assign(body, { systolic: pnNum('ncSys'), diastolic: pnNum('ncDia'), pulse: pnNum('ncPulse') });
    else Object.assign(body, { glucose: pnNum('ncGlu'), glucoseUnit: pnVal('ncUnit'), glucoseContext: pnVal('ncCtx') });
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            await invFetch(r ? `/api/ncd/readings/${r.id}` : '/api/ncd/readings', {
                method: r ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
            });
            await ncAfterSave(r ? 'Reading corrected. The earlier version is kept in the history.' : 'Reading saved.');
        } catch (err) { notify(err.message, 'error'); }
    });
}

async function ncVoidReading(id) {
    const result = await askConfirm({
        title: 'Void this reading?',
        message: 'Use only for a reading entered by mistake. It stays in the list, crossed out, with your reason.',
        reasons: ['Wrong patient', 'Entered twice', 'Wrong values'],
        reasonRequired: true,
        confirmLabel: 'Void reading',
        danger: true
    });
    if (!result) return;
    try { await invPost(`/api/ncd/readings/${id}/void`, { reason: result.reason }); await ncAfterSave('Reading voided.'); }
    catch (err) { notify(err.message, 'error'); }
}

// ======================================================================
// REFERRALS
// Refer a patient from their profile, print the referral slip (with a
// return slip for the receiving facility), record the feedback, then close.
// Urgency and all clinical text are written by staff.
// ======================================================================
let rfCurrent = null;        // open referral
let rfNewRecordId = null;    // patient being referred
let rfEditing = false;
let rfFacilities = [];       // facilities used before, as suggestions

const RF_STATUS_TEXT = { PENDING: 'Waiting for feedback', FEEDBACK: 'Feedback received', CLOSED: 'Closed', CANCELLED: 'Cancelled' };
const RF_STATUS_CLASS = { PENDING: 'is-warn', FEEDBACK: 'is-ok', CLOSED: '', CANCELLED: '' };
const RF_URGENCY_TEXT = { ROUTINE: 'Routine', URGENT: 'Urgent', EMERGENCY: 'Emergency' };
const RF_URGENCY_CLASS = { ROUTINE: '', URGENT: 'is-warn', EMERGENCY: 'is-bad' };

function rfName(p) { return p ? [p.lastName, [p.firstName, p.middleName].filter(Boolean).join(' ')].filter(Boolean).join(', ') : ''; }

async function loadReferrals() {
    const body = document.getElementById('rfBody');
    const qs = new URLSearchParams({
        status: document.getElementById('rfStatus').value, urgency: document.getElementById('rfUrgency').value,
        overdue: document.getElementById('rfOverdue').checked, q: document.getElementById('rfSearch').value.trim()
    });
    try {
        const data = await invFetch(`/api/referrals?${qs}`);
        const s = data.summary;
        rfFacilities = [...new Set(data.rows.map(r => r.receivingFacility))].concat(rfFacilities).filter((v, i, a) => a.indexOf(v) === i).slice(0, 50);
        document.getElementById('rfSummary').innerHTML = `
            <span class="inv-chip ${s.pending ? 'is-warn' : ''}"><strong>${s.pending}</strong> waiting for feedback</span>
            <span class="inv-chip ${s.feedbackOverdue ? 'is-bad' : ''}"><strong>${s.feedbackOverdue}</strong> no feedback after ${data.feedbackOverdueDays} days</span>
            <span class="inv-chip ${s.urgentPending ? 'is-bad' : ''}"><strong>${s.urgentPending}</strong> urgent/emergency pending</span>
            <span class="inv-chip"><strong>${s.returnDue}</strong> return visit due</span>
            <span class="inv-chip"><strong>${s.thisMonth}</strong> referred this month</span>`;
        body.innerHTML = data.rows.length
            ? data.rows.map(r => `
                <tr>
                    <td>${invDate(r.referralDate)}</td>
                    <td><strong>${escapeHtml(rfName(r.patient))}</strong><br><span class="mp-muted">${r.patient && r.patient.age != null ? r.patient.age + ' yrs · ' : ''}${escapeHtml(r.patient ? r.patient.contact || '' : '')}</span></td>
                    <td>${escapeHtml(r.receivingFacility)}${r.urgency !== 'ROUTINE' ? ` <span class="inv-status ${RF_URGENCY_CLASS[r.urgency]}">${RF_URGENCY_TEXT[r.urgency]}</span>` : ''}</td>
                    <td>${escapeHtml(r.reason)}</td>
                    <td><span class="inv-status ${RF_STATUS_CLASS[r.status]}">${RF_STATUS_TEXT[r.status]}</span>${r.feedbackOverdue ? '<br><span class="inv-status is-bad">feedback overdue</span>' : ''}</td>
                    <td><button type="button" class="user-action-btn reset" onclick="openReferral(${r.id})">Open</button></td>
                </tr>`).join('')
            : '<tr><td colspan="6" class="mp-empty">No referrals match.</td></tr>';
    } catch (err) {
        body.innerHTML = `<tr><td colspan="6" class="mp-empty" style="color:var(--danger);">${escapeHtml(err.message)}</td></tr>`;
    }
}

let rfSearchTimer = null;
document.addEventListener('DOMContentLoaded', () => {
    const search = document.getElementById('rfSearch');
    if (search) search.addEventListener('input', () => { clearTimeout(rfSearchTimer); rfSearchTimer = setTimeout(loadReferrals, 250); });
    ['rfStatus', 'rfUrgency', 'rfOverdue'].forEach(id => {
        const el = document.getElementById(id);
        if (el) el.addEventListener('change', loadReferrals);
    });
});

function rfCloseNew() { rfNewRecordId = null; document.getElementById('rfNewCard').hidden = true; }
function rfCloseDetail() { rfCurrent = null; rfEditing = false; document.getElementById('rfDetail').hidden = true; }

function rfForm(r, rec) {
    const v = r || {};
    let summary = v.clinicalSummary || '';
    if (!r && rec) {
        // Start from what the profile already holds; staff edit as needed.
        const vitals = [rec.bloodPressure && `BP ${rec.bloodPressure}`, rec.temperature && `Temp ${rec.temperature}`,
            rec.heartRate && `HR ${rec.heartRate}`, rec.weight && `Wt ${rec.weight}`, rec.height && `Ht ${rec.height}`].filter(Boolean).join(', ');
        summary = [rec.chiefComplaint && `Chief complaint: ${rec.chiefComplaint}`, vitals && `Vital signs: ${vitals}`,
            rec.diagnosis && `Assessment: ${rec.diagnosis}`].filter(Boolean).join('\n');
    }
    return `
        <form class="inv-form" id="rfForm" onsubmit="event.preventDefault(); rfSave(this);">
            <div class="inv-grid">
                <div><label class="field-label" for="rfDate">Referral date</label>
                    <input id="rfDate" class="form-input" type="date" required max="${manilaDay(0)}" value="${escapeAttr(v.referralDate || manilaDay(0))}"></div>
                <div><label class="field-label" for="rfUrg">Urgency (staff decision)</label>
                    <select id="rfUrg" class="form-input">${Object.keys(RF_URGENCY_TEXT).map(k => `<option value="${k}" ${v.urgency === k ? 'selected' : ''}>${RF_URGENCY_TEXT[k]}</option>`).join('')}</select></div>
            </div>
            <div class="inv-grid inv-grid-2">
                <div><label class="field-label" for="rfFacility">Referred to (facility)</label>
                    <input id="rfFacility" class="form-input" maxlength="150" required list="rfFacilityList" value="${escapeAttr(v.receivingFacility || '')}">
                    <datalist id="rfFacilityList">${rfFacilities.map(f => `<option value="${escapeAttr(f)}"></option>`).join('')}</datalist></div>
                <div><label class="field-label" for="rfAddress">Facility address (optional)</label>
                    <input id="rfAddress" class="form-input" maxlength="200" value="${escapeAttr(v.facilityAddress || '')}"></div>
            </div>
            <label class="field-label" for="rfReason">Reason for referral</label>
            <textarea id="rfReason" class="form-input pn-text" maxlength="500" rows="2" required>${escapeHtml(v.reason || '')}</textarea>
            <label class="field-label" for="rfSummaryText">Clinical summary: findings, vital signs, care given (optional)</label>
            <textarea id="rfSummaryText" class="form-input pn-text" maxlength="2000" rows="4">${escapeHtml(summary)}</textarea>
            <label class="field-label" for="rfTransport">Transport / companion notes (optional)</label>
            <input id="rfTransport" class="form-input" maxlength="500" value="${escapeAttr(v.transportNotes || '')}">
            <div class="mp-actions">
                <button type="submit" class="btn btn-primary inv-btn">${r ? 'Save changes' : 'Save referral'}</button>
                ${r ? '<button type="button" class="btn outline-btn inv-btn" onclick="rfEditing = false; rfRender()">Cancel</button>' : ''}
            </div>
        </form>`;
}

// From a patient profile.
async function referForProfile() {
    if (!currentProfileId) return;
    const id = currentProfileId;
    switchTab('referrals');
    let rec;
    try { rec = await invFetch(`/api/records/${id}`); } catch (err) { notify(err.message, 'error'); return; }
    rfNewRecordId = id;
    document.getElementById('rfNewSub').textContent =
        `${rfName(rec)}${rec.age ? ' · ' + rec.age + ' yrs' : ''}${rec.gender ? ' · ' + rec.gender : ''}${rec.queueNum ? ' · ticket ' + rec.queueNum : ''}`;
    document.getElementById('rfNewBody').innerHTML = rfForm(null, rec);
    rfNewRequestId = invNewRequestId();
    const card = document.getElementById('rfNewCard');
    card.hidden = false;
    card.scrollIntoView({ behavior: 'smooth', block: 'start' });
    document.getElementById('rfFacility').focus({ preventScroll: true });
}
let rfNewRequestId = null;

function rfBodyFromForm() {
    return {
        referralDate: pnVal('rfDate'), urgency: pnVal('rfUrg'), receivingFacility: pnVal('rfFacility'), facilityAddress: pnVal('rfAddress'),
        reason: pnVal('rfReason'), clinicalSummary: pnVal('rfSummaryText'), transportNotes: pnVal('rfTransport')
    };
}

async function rfSave(form) {
    const editing = rfEditing && rfCurrent;
    const body = rfBodyFromForm();
    if (editing) body.expectedUpdatedAt = rfCurrent.updatedAt;
    else { body.recordId = rfNewRecordId; body.requestId = rfNewRequestId; }
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try {
            const saved = await invFetch(editing ? `/api/referrals/${rfCurrent.id}` : '/api/referrals', {
                method: editing ? 'PUT' : 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
            });
            notify(editing ? 'Referral updated.' : 'Referral saved. Print the referral slip for the patient.', 'success');
            rfCloseNew();
            await openReferral(saved.id);
            loadReferrals();
        } catch (err) { notify(err.message, 'error'); }
    });
}

async function openReferral(id) {
    try { rfCurrent = await invFetch(`/api/referrals/${id}`); } catch (err) { notify(err.message, 'error'); return; }
    rfEditing = false;
    rfRender();
    const panel = document.getElementById('rfDetail');
    panel.hidden = false;
    panel.scrollIntoView({ behavior: 'smooth', block: 'start' });
}

function rfRender() {
    const r = rfCurrent;
    const p = r.patient || {};
    document.getElementById('rfDetailTitle').textContent = `Referral of ${rfName(p)}`;
    document.getElementById('rfDetailSub').textContent =
        `${formatLongDate(r.referralDate)} · to ${r.receivingFacility} · by ${r.createdBy || ''}`;
    if (rfEditing) { document.getElementById('rfDetailBody').innerHTML = rfForm(r); return; }

    const open = r.status === 'PENDING' || r.status === 'FEEDBACK';
    document.getElementById('rfDetailBody').innerHTML = `
        <div class="rf-status-row">
            <span class="inv-status ${RF_STATUS_CLASS[r.status]}">${RF_STATUS_TEXT[r.status]}</span>
            <span class="inv-status ${RF_URGENCY_CLASS[r.urgency]}">${RF_URGENCY_TEXT[r.urgency]}</span>
            ${r.feedbackOverdue ? '<span class="inv-status is-bad">No feedback yet: follow up with the facility or the patient</span>' : ''}
        </div>
        <dl class="nc-facts rf-facts">
            <div><dt>Patient</dt><dd>${escapeHtml(rfName(p))}${p.age != null ? `, ${p.age} yrs` : ''}${p.gender ? `, ${escapeHtml(p.gender)}` : ''}<br><span class="mp-muted">${escapeHtml(p.contact || '')}${p.address ? ' · ' + escapeHtml(p.address) : ''}</span></dd></div>
            <div><dt>Referred to</dt><dd>${escapeHtml(r.receivingFacility)}${r.facilityAddress ? `<br><span class="mp-muted">${escapeHtml(r.facilityAddress)}</span>` : ''}</dd></div>
            <div><dt>Reason</dt><dd>${escapeHtml(r.reason)}</dd></div>
            <div><dt>Transport / companion</dt><dd>${escapeHtml(r.transportNotes || '-')}</dd></div>
        </dl>
        <h3 class="mp-sub inv-sub">Clinical summary</h3>
        <p class="rf-pre">${escapeHtml(r.clinicalSummary || '-')}</p>
        ${r.status === 'CANCELLED' ? `<p class="pn-note"><strong>Cancelled:</strong> ${escapeHtml(r.cancelReason || '')}</p>` : ''}
        ${r.feedbackNotes ? `
            <h3 class="mp-sub inv-sub">Feedback from the receiving facility</h3>
            <p class="rf-pre">${escapeHtml(r.feedbackNotes)}</p>
            <p class="mp-muted">${escapeHtml(formatLongDate(r.feedbackDate))}${r.feedbackFrom ? ' · from ' + escapeHtml(r.feedbackFrom) : ''}${r.returnVisitDate ? ' · return visit ' + escapeHtml(formatLongDate(r.returnVisitDate)) : ''}</p>` : ''}
        ${r.closeNote ? `<p class="pn-note"><strong>Closed:</strong> ${escapeHtml(r.closeNote)}</p>` : ''}
        ${open ? `
            <form class="inv-form" id="rfFeedbackForm" onsubmit="event.preventDefault(); rfSaveFeedback(this);" style="margin-top:16px;">
                <h3 class="mp-sub">${r.feedbackNotes ? 'Update the feedback' : 'Record feedback (from the return slip, a call or the patient)'}</h3>
                <div class="inv-grid">
                    <div><label class="field-label" for="rfFbDate">Feedback date</label>
                        <input id="rfFbDate" class="form-input" type="date" required min="${escapeAttr(r.referralDate)}" max="${manilaDay(0)}" value="${escapeAttr(r.feedbackDate || manilaDay(0))}"></div>
                    <div><label class="field-label" for="rfFbFrom">From (optional)</label>
                        <input id="rfFbFrom" class="form-input" maxlength="150" value="${escapeAttr(r.feedbackFrom || '')}" placeholder="Doctor / department"></div>
                    <div><label class="field-label" for="rfFbBack">Return visit here (optional)</label>
                        <input id="rfFbBack" class="form-input" type="date" min="${escapeAttr(r.referralDate)}" value="${escapeAttr(r.returnVisitDate || '')}"></div>
                </div>
                <label class="field-label" for="rfFbNotes">Outcome as reported by the receiving facility</label>
                <textarea id="rfFbNotes" class="form-input pn-text" maxlength="2000" rows="3" required>${escapeHtml(r.feedbackNotes || '')}</textarea>
                <div class="mp-actions"><button type="submit" class="btn btn-primary inv-btn">Save feedback</button></div>
            </form>` : ''}
        <div class="mp-actions" style="margin-top:14px;">
            ${r.status === 'PENDING' ? '<button type="button" class="btn outline-btn inv-btn" onclick="rfEditing = true; rfRender()">Edit referral</button>' : ''}
            ${open ? '<button type="button" class="btn outline-btn inv-btn" onclick="rfClose()">Close referral</button>' : ''}
            ${r.status === 'PENDING' ? '<button type="button" class="btn outline-btn inv-btn" onclick="rfCancel()">Cancel referral</button>' : ''}
            <button type="button" class="btn outline-btn inv-btn" onclick="rfOpenProfile()">Patient profile</button>
        </div>
        <p class="mp-muted pn-meta">Created ${escapeHtml(formatDutyStamp(r.createdAt))} by ${escapeHtml(r.createdBy || '')} · last saved ${escapeHtml(formatDutyStamp(r.updatedAt))} by ${escapeHtml(r.updatedBy || '')}</p>`;
}

function rfOpenProfile() { if (rfCurrent) { profileReturnTab = 'records'; viewPatientRecord(rfCurrent.patientRecordId); } }

async function rfAfter(message) {
    notify(message, 'success');
    await openReferral(rfCurrent.id);
    loadReferrals();
}

async function rfSaveFeedback(form) {
    const body = {
        feedbackDate: pnVal('rfFbDate'), feedbackFrom: pnVal('rfFbFrom'), returnVisitDate: pnVal('rfFbBack'),
        notes: pnVal('rfFbNotes'), expectedUpdatedAt: rfCurrent.updatedAt
    };
    await withBusy(form.querySelector('button[type=submit]'), 'Saving…', async () => {
        try { await invPost(`/api/referrals/${rfCurrent.id}/feedback`, body); await rfAfter('Feedback saved.'); }
        catch (err) { notify(err.message, 'error'); }
    });
}

async function rfClose() {
    const noFeedback = rfCurrent.status === 'PENDING';
    const result = await askConfirm({
        title: 'Close this referral?',
        message: noFeedback ? 'No feedback was recorded. Write why it is being closed.' : 'Use when the follow-up is done (for example the patient came back).',
        input: { label: noFeedback ? 'Reason' : 'Note (optional)', maxLength: 500, minLength: noFeedback ? 3 : 0, tooShort: 'Write why it is being closed.' },
        confirmLabel: 'Close referral'
    });
    if (!result) return;
    try { await invPost(`/api/referrals/${rfCurrent.id}/close`, { note: (result.value || '').trim() }); await rfAfter('Referral closed.'); }
    catch (err) { notify(err.message, 'error'); }
}

async function rfCancel() {
    const result = await askConfirm({
        title: 'Cancel this referral?',
        message: 'Use when the referral was not sent or is no longer needed. It stays in the list as cancelled.',
        reasons: ['Patient declined', 'Not needed after reassessment', 'Entered by mistake'],
        reasonRequired: true,
        confirmLabel: 'Cancel referral',
        danger: true
    });
    if (!result) return;
    try { await invPost(`/api/referrals/${rfCurrent.id}/cancel`, { reason: result.reason }); await rfAfter('Referral cancelled.'); }
    catch (err) { notify(err.message, 'error'); }
}

// Printable referral slip with a return slip for the receiving facility.
function rfPrint() {
    const r = rfCurrent;
    const p = r.patient || {};
    const e = escapeHtml;
    const line = (label, value) => `<tr><th>${label}</th><td>${value || '&nbsp;'}</td></tr>`;
    const html = `<!doctype html><html><head><meta charset="utf-8"><title>Referral slip</title>
        <style>
            @page { size: A4; margin: 14mm; }
            body { font-family: Arial, sans-serif; font-size: 11pt; color: #000; }
            h1 { font-size: 14pt; margin: 0; text-align: center; } .sub { text-align: center; font-size: 9pt; margin: 2px 0 10px; }
            h2 { font-size: 12pt; text-align: center; margin: 8px 0; letter-spacing: 1px; }
            table { width: 100%; border-collapse: collapse; margin-bottom: 8px; }
            th { text-align: left; width: 30%; vertical-align: top; padding: 4px 6px; border: 1px solid #000; font-weight: bold; }
            td { padding: 4px 6px; border: 1px solid #000; vertical-align: top; white-space: pre-wrap; }
            .sign { display: flex; justify-content: space-between; margin-top: 24px; gap: 24px; } .sign div { flex: 1; border-top: 1px solid #000; text-align: center; padding-top: 3px; font-size: 9pt; }
            .cut { border-top: 1px dashed #000; margin: 22px 0 8px; text-align: center; font-size: 8pt; }
            .blank td { height: 22px; }
        </style></head><body>
        <h1>BUAYA HEALTH CENTER</h1>
        <p class="sub">Gen. Aviation Road, Buaya, Lapu-Lapu City</p>
        <h2>REFERRAL SLIP</h2>
        <table>
            ${line('Date', e(formatLongDate(r.referralDate)))}
            ${line('Urgency', e(RF_URGENCY_TEXT[r.urgency]))}
            ${line('Referred to', e(r.receivingFacility) + (r.facilityAddress ? '<br>' + e(r.facilityAddress) : ''))}
            ${line('Patient', e(rfName(p)))}
            ${line('Age / Sex', e([p.age != null ? p.age + ' yrs' : '', p.gender].filter(Boolean).join(' / ')))}
            ${line('Birthday', e(p.bday ? formatLongDate(p.bday) : ''))}
            ${line('Address', e(p.address || ''))}
            ${line('Contact no.', e(p.contact || ''))}
            ${line('Case no.', e(p.caseNo || ''))}
            ${line('Reason for referral', e(r.reason))}
            ${line('Clinical summary', e(r.clinicalSummary || ''))}
            ${line('Transport / companion', e(r.transportNotes || ''))}
        </table>
        <div class="sign"><div>Referred by (name and signature)</div><div>Designation</div></div>
        <div class="cut">- - - - - - - - - - cut here - - - - - - - - - -</div>
        <h2>RETURN SLIP</h2>
        <p style="font-size:9pt;margin:0 0 6px;">To be filled by the receiving facility and returned to Buaya Health Center with the patient.</p>
        <table class="blank">
            ${line('Patient', e(rfName(p)))}
            ${line('Referral date', e(formatLongDate(r.referralDate)))}
            ${line('Date seen', '')}
            ${line('Findings / diagnosis', '<br><br>')}
            ${line('Action taken / treatment', '<br><br>')}
            ${line('Recommendations / follow-up', '<br><br>')}
        </table>
        <div class="sign"><div>Attending physician (name and signature)</div><div>Date</div></div>
        </body></html>`;
    const frame = document.createElement('iframe');
    frame.style.cssText = 'position:fixed;right:0;bottom:0;width:0;height:0;border:0;';
    document.body.appendChild(frame);
    frame.contentDocument.open();
    frame.contentDocument.write(html);
    frame.contentDocument.close();
    setTimeout(() => {
        frame.contentWindow.focus();
        frame.contentWindow.print();
        setTimeout(() => frame.remove(), 1000);
    }, 200);
}
