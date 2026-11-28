# QuickMend

QuickMend is an ASP.NET Core queue and patient-record system using MySQL/MariaDB.

## Project layout

```text
QuickMend/
|-- QuickMend1.slnx
|-- database/
|   |-- quickmend_schema.sql
|   `-- schema_records_update.sql
|-- QuickMendKiosk/        Walk-in kiosk app (.exe, silent ticket printing)
|-- QuickMendMonitor/      Separate display-only queue monitor service
`-- QuickMend1/
    |-- Controllers/       HTTP and API endpoints
    |-- Data/              Entity Framework database context
    |-- Models/            Database entities
    |-- Views/             Razor pages
    |-- wwwroot/           Browser CSS and JavaScript
    |-- appsettings.json   Runtime configuration
    `-- Program.cs         Application startup
```

## Run locally

1. Install the .NET 10 SDK.
2. Start MySQL/MariaDB on port `3306`.
3. Import `database/quickmend_schema.sql`.
4. If there are no staff users yet, set a one-time bootstrap administrator password (at least 10 characters; any letters, numbers, spaces or symbols):

```powershell
$env:InitialAdmin__Username = "admin"
$env:InitialAdmin__Password = "UseYourOwnPassword2026"
dotnet run --project .\QuickMend1\QuickMend1.csproj
```

The application uses `http://localhost:5232` from the project launch settings.
Once the administrator has been created, remove `InitialAdmin__Password` from
the process/deployment environment. The bootstrap value is only read when the
staff table has no users.
Staff sign-in has no inactivity timeout. The session cookie ends when the
browser session closes, when the user logs out, or when their account is
deactivated.

The monitor runs as a separate web service. For local testing, point it at the
running account app and start it in another terminal:

```powershell
$env:QuickMend__ApiBaseUrl = "http://localhost:5232/"
dotnet run --project .\QuickMendMonitor\QuickMendMonitor.csproj
```

Set `QueueMonitor__BaseUrl` on the account app to the monitor URL printed by
`dotnet run` to make the staff portal's **Live Monitor** link open it.

For hosted environments:

```text
ConnectionStrings__QuickMend=<provider connection string>
InitialAdmin__Username=<first administrator username>
InitialAdmin__Password=<at least 10 characters>
```

Use a least-privilege database account. Production startup rejects a blank
database password or the MySQL `root` account.

The application creates all tables when the connected database is empty. For
an existing database, startup adds new nullable/audit columns without removing
existing records; the SQL scripts in `database/` are also available for manual
schema upgrades.

## Registration types

- **I'm at the clinic** creates a same-day walk-in queue ticket. It is only
  offered in the **QuickMend Kiosk app** (see below), which has no login and
  never shows a staff dashboard. The kiosk also offers "Plan a visit", so a
  patient can book another day when today's walk-ins are full. The hosted
  website is for **online registration only**: in any browser it shows
  "Plan a visit" and a note pointing walk-in patients to the kiosk. Staff sign
  in on the website. The kiosk shows only the
  patient screens, clears a half-filled form after 2 minutes, and is turned
  off from the small link under the card.
- **Plan a future visit** submits a request for a visit **date**. The
  receptionist calls the patient on their contact number, agrees on a time and
  confirms the request with that appointment time.

Configure actual appointment capacity and confirmation operations with the
clinic before presenting the request as a guaranteed booking.

## Rooms, assigned doctors/nurses and In/Out

- When the Admin creates a **Doctor** or **Nurse** account, they assign a
  **room** (Staff accounts, Room field). Typing a new name (e.g. "Room 3")
  adds that room. A nurse assisting a doctor gets the doctor's room. The
  Admin can move them later with **Change Room**.
- Doctors and nurses see only **their** room in **My room**, with the patient
  they are attending shown as **Assisting**, and can only press **Done** for
  that room (enforced by the server).
- Each doctor/nurse presses **Time in** when they start and **Time out** when
  they leave; signing out also sets Out. A room whose assigned doctors/nurses
  are all **Out** shows as **Out** on the receptionist's screen and cannot be
  sent patients (the server refuses the call). Rooms nobody is assigned to
  work as before.
- Rooms come from `Clinic:Rooms` plus every room assigned to an active doctor
  or nurse.
- **My patients** (doctor/nurse landing tab) lists the patients the desk
  called to *their* room today. **Assisting now** shows the patient's
  details, reason for visit, vital signs and progress, with **Start
  consultation** (doctor, opens the diagnosis), **Record vital signs**
  (nurse), **Medical examination** and **Done, ready for next**. Below it,
  **Seen today** lists earlier patients. The server returns only the
  caller's own room (`GET /api/queue/my-patients`).
- **Time in records** (Admin, under Staff accounts): every Time in / Time out
  is saved in `staff_duty_log`, including the automatic Outs (signed out,
  account deactivated, room changed). The report shows each shift with its
  hours, totals per person, a date range of up to 92 days, a per-person
  filter and a CSV download.

## Medicines (inventory and dispensing)

**Medicines** in the staff sidebar (Admin, Nurse, Doctor).

| Who | Can do |
|---|---|
| Admin, Nurse, Doctor | See stock, lots and history; dispense to a patient |
| Admin, Nurse | Add/edit medicines (turn one off instead of deleting), receive stock |
| Admin only | Adjust a lot's count, dispose (expired/damaged/recalled), reverse a mistaken entry; a reason is always required |
| Receptionist, Kiosk, public | No access |

- Stock is never typed over. Every change is an entry in an append-only
  ledger (`inventory_transactions`): received, dispensed, adjusted,
  disposed, or a reversal that cancels an earlier entry (once). Each entry
  keeps who, when, the lot and the lot balance after it.
- **Dispensing** is always to a patient visit (today's visits, or the patient
  opened from their profile via *Dispense medicine*) and takes the lot that
  expires first. Expired lots are never dispensed; expired stock cannot be
  received. The profile lists *Medicines given this visit*.
- Alerts: out of stock, low stock (at or below the medicine's alert level),
  expiring within `Inventory:NearExpiryDays` (default 90) and expired stock to
  dispose.
- Concurrency: every stock change locks the medicine row, so two people cannot
  give out the same tablets; a form sent twice (double click, retry) is
  recorded once (`request_id`).
- Tables: `medicines`, `medicine_batches`, `inventory_transactions`, created
  automatically on start. The same SQL, with backup and rollback notes, is in
  `database/inventory_module.sql`.
- Instructions typed when dispensing are recorded as written by staff; the
  system does not suggest doses.

## Prenatal care

**Prenatal** in the staff sidebar (Admin, Nurse, Doctor), and **Prenatal
care** on a patient's profile.

- A **pregnancy record** belongs to the patient through the visit where it
  was started. The patient's other visits are recognised with the same rule
  as patient search (last name + first name + birthday). One active pregnancy
  per patient, even if two staff start one at the same moment.
- Pregnancy details: LMP, EDD, gravida/para, obstetric history, and a
  **high-risk flag set by staff with a written reason**. The system never
  decides risk.
- **Prenatal visits** (one per day): date, age of gestation, blood pressure,
  weight, fundal height, fetal heart rate, findings, care given, next visit.
  A visit is linked to that day's visit record when there is one.
- Suggestions only: *LMP + 280 days* for the EDD and *weeks/days from the
  LMP* for the age of gestation are shown with a **Use** button; staff
  confirm or type their own value.
- **Registry**: active (or closed) pregnancies with EDD, last visit and next
  visit; filters for high risk and **follow-up overdue** (the next visit date
  staff set has passed with no newer visit).
- **Closing** records the result (delivered: live birth/stillbirth; ended;
  transferred/moved) and locks the record. Only the Admin can reopen it,
  with a reason.
- Every edit, close and reopen keeps the previous version in
  `clinical_audit` (shared by future health-program modules). Saves made on
  an outdated screen are refused instead of overwriting.
- Plausibility checks only catch typos (e.g. BP must look like 110/70, AOG
  0–45 weeks). Fields and outcome lists should be confirmed against the
  health center's maternal care forms before real use.
- Tables: `pregnancy_episodes`, `prenatal_visits`, `clinical_audit`
  (created on start; SQL with backup/rollback notes in
  `database/maternal_module.sql`).

## Immunization and growth

**Immunization** in the staff sidebar (Admin, Nurse, Doctor), and
**Immunization & growth** on a patient's profile.

- **There is no built-in vaccine schedule.** The Admin keeps the **vaccine
  list** (name as the health center writes it, number of doses in the series,
  notes) from the schedule the health center actually follows (DOH/EPI as
  confirmed by the city health office). Vaccines are turned off, never deleted.
- **Doses**: vaccine, dose number, date given, lot, site, notes and the **next
  due date entered by staff**. Doses are matched to the child across visits
  (same rule as patient search) and linked to that day's visit record. The
  same dose cannot be recorded twice, even by two staff at once. Corrections
  keep the earlier version in `clinical_audit`; a dose entered by mistake is
  **voided by the Admin with a reason** and stays visible, crossed out.
- **Per-child summary**: each vaccine's doses given, series complete, next due
  and overdue.
- **Follow-up list**: doses overdue (the next due date has passed and the
  series is not complete) and due within `Immunization:DueSoonDays`
  (default 14).
- **Growth**: dated weight, length/height, head circumference and MUAC, with
  the child's age at each measurement. No growth standard or nutrition status
  is calculated.
- Checks only catch typos (e.g. a dose before the birthday, a next due date
  on the last dose of a series).
- Tables: `vaccines`, `immunization_doses`, `growth_measurements` (created
  on start; SQL with backup/rollback notes in
  `database/immunization_module.sql`).

## NCD monitoring (hypertension, diabetes)

**NCD monitoring** in the staff sidebar (Admin, Nurse, Doctor), and **NCD
monitoring (BP / glucose)** on a patient's profile.

- **Monitoring is not a diagnosis.** Following a patient for hypertension or
  diabetes starts as *Monitoring (not a diagnosis)*. Only a **doctor's
  assessment**, with a written basis, sets *Confirmed by doctor* or *Ruled
  out by doctor* (or back to monitoring). Nurses and the Admin cannot.
- **Readings are stored as measured and never labelled** (no "high" or
  "normal"): blood pressure (systolic/diastolic, pulse) or blood glucose with
  its unit (mg/dL or mmol/L) and when it was taken (fasting, random, after a
  meal), with date and time. Checks only catch typos (e.g. diastolic higher
  than systolic, a value impossible for the unit, a time in the future).
- Per condition: relevant history, current medicines as reported/recorded,
  next follow-up (set by staff), referral status with where the patient was
  referred. One active entry per patient and condition, even if two staff
  start one at once.
- **Stop follow-up** (moved away, followed elsewhere, declined, died) with a
  reason; **resume** returns it to the status it had (a confirmed diagnosis
  stays confirmed).
- Corrections keep the earlier version in `clinical_audit`; a reading entered
  by mistake is **voided by the Admin with a reason** and stays visible.
- **Registry**: each followed patient with the latest BP and glucose, next
  follow-up (overdue when the date has passed) and referral, with filters.
- Tables: `ncd_conditions`, `ncd_readings` (created on start; SQL with
  backup/rollback notes in `database/ncd_module.sql`).

## Referrals

**Referrals** in the staff sidebar (Admin, Nurse, Doctor), and **Refer
patient** on a patient's profile.

- A referral is made from the patient's visit record: date, receiving
  facility (and address), **urgency chosen by staff** (routine, urgent,
  emergency), reason, clinical summary and transport/companion notes. The
  clinical summary starts from the profile's chief complaint, vital signs and
  assessment, and staff edit it freely.
- **Print referral slip** (A4): Buaya Health Center header, patient details,
  reason and summary, signature lines, and a **return slip** below a cut line
  for the receiving facility to fill in and send back with the patient.
- Status: **Waiting for feedback** → **Feedback received** (date, from whom,
  outcome as reported, return visit here) → **Closed**; or **Cancelled** with
  a reason while still pending. A pending referral can be edited; closing
  without feedback needs a reason.
- The list shows open referrals with filters (status, urgency, search) and
  flags referrals with **no feedback after `Referrals:FeedbackOverdueDays`**
  (default 14). Counts: waiting, feedback overdue, urgent/emergency pending,
  return visits due, referred this month.
- Every edit, feedback, close and cancel keeps the previous version in
  `clinical_audit`; saves from an outdated screen are refused; a form sent
  twice creates one referral.
- Table: `referrals` (created on start; SQL with backup/rollback notes in
  `database/referral_module.sql`).

## Sign-in length

A sign-in lasts one shift: `Auth:SessionHours` (default 12, 1 to 24), then
staff sign in again. The 15-minute screen lock still applies. The login rate
limit is `RateLimits:LoginPerMinute` (default 10 per IP).

## Automated tests

`QuickMend1.Tests` starts the real app against a throwaway MySQL database
(synthetic data only) and drops it afterwards:

```
dotnet test QuickMend1.Tests
```

The MySQL server comes from `QUICKMEND_TEST_MYSQL` (a connection string
without `Database=`), default `Server=localhost;Port=3306;User=root;Password=;`.
Covered: kiosk device key, public queue privacy, role limits, doctor-only
diagnosis, stale-save protection, rooms and In/Out, My patients isolation,
Time in records, and inventory (FEFO, stock limits, double submit, parallel
dispensing, adjust/dispose/reverse permissions, ledger = stock on hand), and prenatal care (patient matching, one active pregnancy, validation, audit and stale saves, close/reopen, overdue follow-up), and immunization (Admin-only vaccine list, duplicate and parallel doses, invalid doses, follow-up, void, audit, growth), and NCD monitoring (doctor-only assessment, one active entry per condition, reading validation with no labels, stop/resume keeps a confirmed diagnosis, void, audit, referral note), and referrals (pending → feedback → closed, validation, double submit, edit only while pending, stale saves, cancel, overdue feedback, access).

## Queue workflow

Walk-in and online are separate lanes with their own numbers (`W-01`, `ON-01`),
lists and "now serving" on the display.

| Lane | Status flow |
|---|---|
| Walk-in | In line → Served, or No-show / Cancelled |
| Online | To confirm → receptionist sets the time (Set time & confirm) or Declines → Checked in on arrival → Served, or No-show / Cancelled |

A no-show or cancelled patient who comes back can be **put back in line**
the same day (they join the end of the line).

**Priority is verified, not self-declared.** A patient who selects Senior
Citizen, PWD or Pregnant shows **Check ID** in the lists and is queued as
Regular until the receptionist presses **Verify ID** (or **Not eligible**,
which keeps them as Regular). The server also refuses Senior Citizen when the
date of birth shows an age under 60.

**Calling.** After CALL / CALL NEXT the patient appears under **Recently
called** with **Undo call** (10 minutes; they keep their original place) and
**Didn't come in** (recorded as a no-show instead of served).

**Consultation rooms.** Set the room names with `Clinic__Rooms` (comma
separated; default `Room 1,Room 2`). When a doctor or nurse finishes, they
press **Done, ready for next** in the **My room** panel on their Queue tab
(choose the room once per device). The desk sees that room turn green with a
**Call next to Room 2** button and a pop-up alert; **Call next patient**
sends the patient to the room that has been ready longest, or asks which room
if none is ready. The monitor shows the number with its room
("W-03 → Room 2") and what each room is serving. Calling the next patient to a
room also closes the previous consultation if Done was not pressed. The
Today page shows the average consultation time.

**History.** Every queue change (registration, confirm, time change, check-in,
call, undo, no-show, cancel, priority check, end-of-day close) is written to
the insert-only `queue_ticket_events` table; open it from **Find a patient →
History**. Tickets still open when their day ends are closed automatically
(requests never confirmed → Cancelled "Expired"; bookings never checked in or
patients never called → No-show).
Every change stores who made it, when, and the reason.

The receptionist sees each patient's contact number and reason for visit,
the times already given out that day, and can **Change time** later.
The Queue List also shows appointment dates in seven-day groups, with pending,
scheduled, and checked-in counts. The pending badge includes requests on other
dates; use the date arrows or select a date to review those requests and their
reasons in the online lane.

Walk-ins are first come, first served (Senior Citizen / PWD / Pregnant first);
their ticket shows how many patients are ahead.

**CALL NEXT PATIENT** chooses across both lanes:

1. Patients whose turn has come, before online patients who arrived early for
   a later appointment.
2. Senior Citizen / PWD / Pregnant first.
3. Then the earliest time: walk-ins from registration; online patients from
   their appointment time if they check in within 30 minutes of it, otherwise
   from their check-in time.

Walk-ins fill the gaps between appointments, and only patients who are present
can be called, so a late or absent online patient holds up no one.

Staff can still press **CALL** on a specific row to serve out of order.
**Find patient** searches by family name, first name or ticket number (last 7
days and upcoming bookings) and can check in or reprint a lost ticket.
Nurses and doctors see the queue read-only (plus their **My room** panel).

**Roles.** Receptionist: queue only. Nurse: intake: vital signs, chief
complaint and details on the patient profile, and the Case Investigation, Pedia
Clinic and Child Health records. Doctor: everything a nurse can do plus the
**diagnosis / recommendations** and the **Medical Examination** form (the
server refuses these from a nurse). Admin: everything, plus staff accounts and
removing records. Kiosk: patient registration only.

**Patient records** list one row per person across all dates, with search
(name, case no., ticket, mobile, barangay) and filters (visit date range, sex,
patient type, form, age), sorting and paging. Visits are joined only when
last name, first name and birthday match; the same name with a different
birthday stays separate and is flagged "Same name, different birthday".

**Patient records** keep a full copy of the record before every save and
delete in `patient_record_audit`. If two people edit the same profile, the
second save is refused with a "reload" message instead of silently erasing the
first person's changes. Only an Admin can remove a record, and a reason is
required.

**Sessions.** A staff screen locks after 15 minutes without use and needs the
same account's password to unlock. Resetting a password signs out every
session opened with the old one. After 10 failed sign-ins an account is
locked for 15 minutes.

**Registration limits.** Anonymous online requests are limited to 5 per
device per 10 minutes, one active ticket per patient per day, at most 60 days
ahead, with an 11-digit 09 mobile number.

**Language.** The patient screens have an English / Filipino switch. Have
clinic staff review the Filipino wording before real use.
The **Live Monitor** opens the separate queue-monitor service. It shows the
latest ticket called and the next five patients in the same combined order
used by **CALL NEXT**; it does not display patient names or reasons.

The Docker image sets `TZ=Asia/Manila` so "today" and ticket times follow
Philippine time on hosts that run in UTC (such as Railway).

## Walk-in kiosk app (QuickMend Kiosk)

Registration has two channels that share the same server and queue:

- **Website**: patients book **online appointments** ("Plan a visit"). The
  public site does not offer walk-in registration.
- **QuickMend Kiosk** (`QuickMendKiosk/`, Windows `.exe`): the clinic's
  walk-in registration screen. It opens the QuickMend site full screen in an
  embedded Edge (WebView2) window and prints each walk-in ticket straight to
  the thermal printer, with no print dialog.

The kiosk app has **no login**. It proves it is the clinic's kiosk with a
secret **device key**: the app adds it (header `X-QuickMend-Kiosk-Key`) to its
requests to the QuickMend API, and the server accepts walk-in tickets only
from requests carrying that key (or from signed-in Receptionist/Admin/Kiosk
staff accounts). Without the key, anyone on the internet could take a place
in the walk-in line. Staff turn the kiosk off by closing the app.

Set the same key in both places:

- Server (Railway variable): `Kiosk__DeviceKey=<key>` (at least 32 characters)
- Kiosk app: `"DeviceKey": "<key>"` in `kiosk.json`

To change the key, set a new one on the server and in `kiosk.json`.

### Build

```powershell
dotnet publish .\QuickMendKiosk\QuickMendKiosk.csproj -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
  -o .\dist\QuickMendKiosk
```

Copy `QuickMendKiosk.exe` and `kiosk.json` to the kiosk PC. No .NET install
is needed; the Microsoft Edge WebView2 Runtime is required (built into
Windows 11).

### Configure (`kiosk.json`, next to the .exe)

| Setting | Default | Meaning |
|---|---|---|
| `Url` | `https://quickmend-production.up.railway.app/` | QuickMend site to open |
| `PrinterName` | `OC-58IIH` | Windows printer that receives tickets |
| `PaperWidthMm` | `48` | Printable width (58 mm roll = 48 mm) |
| `Fullscreen` | `true` | `false` = normal test window that can be moved and closed |
| `DeviceKey` | | Kiosk device key (same as `Kiosk__DeviceKey` on the server). Paste it once in plain text; on first start the app encrypts it for this Windows user (saved back as `dpapi:...`). Paste it again after copying `kiosk.json` to another PC. |

Print steps are logged to `%LOCALAPPDATA%\QuickMendKioskApp\kiosk.log`
(steps and results only, no patient data).

### Testing on a laptop

`dist/QuickMendKiosk/` holds `QuickMendKiosk.exe` and `kiosk.json`. For
testing, `kiosk.json` points at the hosted site with `"Fullscreen": false`
(normal window). Set the same `DeviceKey` on the server, then start the app. To test against a local server instead, run the web app
(`dotnet run --project .\QuickMend1\QuickMend1.csproj`) and set `Url` to
`http://localhost:5232/`.

For the clinic PC, set `"Fullscreen": true`.

### Ticket printer (OC-58IIH, 57 x 50 mm roll)

1. Install the Xprinter receipt driver (the OC-58IIH is an XP-58IIH-class
   printer; driver from the XP-58IIH page on xprintertech.com).
2. Add the printer with the **Xprinter XP-58** driver on its USB port and name
   it `OC-58IIH` (or set `PrinterName` to its name).
3. Test it: `QuickMendKiosk.exe --test-print` prints a sample ticket.

The app sizes each page to the ticket's height, so the roll does not feed a
long blank strip. The time printed on a ticket is the server's `CreatedAt`
(clinic time, Asia/Manila), so reprints show the original issue time.

### Use

- Start `QuickMendKiosk.exe`. It shows patient registration only (walk-in
  and online); nobody signs in.
- To start it with Windows, put a shortcut to the .exe in `shell:startup`.
- Staff close the app with **Ctrl+Shift+Q** (or Alt+F4) and confirm.
  **F5** reloads. If the server cannot be reached the app shows a
  "Connecting…" screen and retries every 10 seconds.


## Railway deployment (demo)

The root `Dockerfile` publishes the .NET app and listens on Railway's `PORT`.
Use [.env.example](./.env.example) as the variable template; the local `.env`
is ignored and must not be committed. Railway does not load a project `.env`
file automatically, so add the entries to the app service's **Variables**.
Change `MySQL` in the connection-string references if your database service
has a different name. Replace every password placeholder with a unique secret;
do not use the example values.

For a demo deployment:

1. Push this folder to a Git repository and create a Railway project from it.
2. Add a MySQL service in the same Railway project and attach a persistent volume.
3. Configure the app's `ConnectionStrings__QuickMend` with the MySQL service
   host, port, database, and a dedicated application user (not `root`).
   The application database user needs table-creation/alter permissions for
   first startup and schema upgrades, plus normal read/write permissions.
   Create that user in the MySQL service using the same username/password
   configured as `QUICKMEND_DB_USER` and `QUICKMEND_DB_PASSWORD`:

   ```sql
   CREATE USER 'quickmend_app'@'%' IDENTIFIED BY 'replace-with-the-same-password';
   GRANT SELECT, INSERT, UPDATE, DELETE, CREATE, ALTER, INDEX
     ON `your_database_name`.* TO 'quickmend_app'@'%';
   ```

   Replace the database name and password with the actual MySQL service values.
4. Set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so HTTPS redirects and
   per-IP login throttling use Railway's forwarded request information. Only
   enable this when the app is reachable through Railway's trusted ingress;
   do not expose the container directly.
5. Configure `InitialAdmin__Username` and a unique
   `InitialAdmin__Password` of at least 10 characters for the first start.
   Remove `InitialAdmin__Password` and its `INITIAL_ADMIN_PASSWORD` source
   variable once the first admin has been created.
6. Add a public domain to the account/app service. Keep the database private.
7. Add another service from the same GitHub repository, name it `QueueMonitor`,
   and set its root directory to `/QuickMendMonitor`. This service has no
   database credentials; its server-side proxy calls the display-only API.
   Set its variable:

   ```text
   QuickMend__ApiBaseUrl=https://${{QuickMend.RAILWAY_PUBLIC_DOMAIN}}
   ```

   Replace `QuickMend` in the reference with the exact account/app service
   name if yours differs. Add a public domain to `QueueMonitor`, then set the
   account/app service variable to
   `QueueMonitor__BaseUrl=https://${{QueueMonitor.RAILWAY_PUBLIC_DOMAIN}}`.
   The staff portal's **Live Monitor** link redirects to this separate service.
   Set the monitor service health-check path to `/health` if you enable Railway
   health checks.

Railway's current Free plan includes $1/month of usage credit; services sleep
after a period of inactivity and wake on a request. This can be enough for a
small classroom/demo workload, but it does not promise always-on hosting.
Monitor usage and back up the database independently. For a continuously
available app, budget for a paid plan.

Do not store real patient information on a free/demo deployment. Before any
real clinic use, obtain the clinic's privacy/security approval, verify
applicable health-data compliance and contractual protections, and set up
access auditing, backups, retention, and incident response.
