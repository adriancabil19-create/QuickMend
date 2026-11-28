# QuickMend

QuickMend is an ASP.NET Core queue and patient-record system using MySQL/MariaDB.

## Project layout

```text
QuickMend/
|-- QuickMend1.slnx
|-- database/
|   |-- quickmend_schema.sql
|   `-- schema_records_update.sql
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

- **I'm at the clinic** creates a same-day walk-in queue ticket. This only
  works on the clinic's **registration kiosk**: a PC or tablet signed in with
  a staff account whose role is **Kiosk** (create it under Staff accounts).
  On any other device the button tells the patient to use the kiosk, so
  nobody can take a place in line from home. The kiosk shows only the
  patient screens, clears a half-filled form after 2 minutes, and is turned
  off from the small link under the card.
- **Plan a future visit** submits a request for a visit **date**. The
  receptionist calls the patient on their contact number, agrees on a time and
  confirms the request with that appointment time.

Configure actual appointment capacity and confirmation operations with the
clinic before presenting the request as a guaranteed booking.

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

## Kiosk ticket printer

Walk-in and appointment slips are printed from the kiosk browser
(`printQueueTicket` in `wwwroot/js/site.js`) as a 58 mm HTML page, so the
printer must be attached to the kiosk PC, not the server.

1. Install the Xprinter receipt driver (the OC-58IIH is an XP-58IIH-class
   printer; driver from the XP-58IIH page on xprintertech.com). Choose the
   58 mm / XP-58 model and the printer's USB port (e.g. `USB004`). Do not use
   "Generic / Text Only": it drops the large queue number and formatting.
2. In **Printing Preferences**, set the paper size to the 58 mm roll
   (continuous) size. A Letter/A4 page size causes a long blank feed after
   every ticket.
3. Make it the Windows default printer and turn off
   "Let Windows manage my default printer".
4. Start the browser in kiosk mode with silent printing (close other browser
   windows first, or the flag is ignored):

```text
msedge.exe --kiosk http://<server>/ --edge-kiosk-type=fullscreen --kiosk-printing
```

5. Sign that browser in with a **Kiosk** account.

The time printed on a slip is the ticket's server `CreatedAt` (clinic time,
Asia/Manila), so reprints show the original issue time.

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
