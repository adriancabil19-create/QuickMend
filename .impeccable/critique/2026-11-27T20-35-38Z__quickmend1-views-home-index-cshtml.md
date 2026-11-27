---
target: critique everything
total_score: 20
max_score: 40
na_heuristics: 
p0_count: 1
p1_count: 4
target_identity: "file:C:\\Users\\Chad\\Downloads\\Thesis 2-20261127T153823Z-1-001\\QuickMend\\QuickMend1\\Views\\Home\\Index.cshtml"
target_fingerprint: "sha256:a46965c7aec2c645d5f3045207c117facfb6f89dc7f125d820691d4c608c0ec2"
target_path: "C:\\Users\\Chad\\Downloads\\Thesis 2-20261127T153823Z-1-001\\QuickMend\\QuickMend1\\Views\\Home\\Index.cshtml"
timestamp: 2026-11-27T20-35-38Z
slug: quickmend1-views-home-index-cshtml
---
Method: dual-agent (A: design review · B: detector). Source-only; no browser available, app needs MySQL.
Target: whole UI — QuickMend1 staff/patient portal (Index.cshtml, _Layout, site.css, site.js) + QuickMendMonitor.

Heuristics: 1 Status 2 · 2 Real world 3 · 3 Control 2 · 4 Consistency 1 · 5 Error prevention 2 · 6 Recognition 2 · 7 Efficiency 1 · 8 Minimalist 2 · 9 Error recovery 2 · 10 Help 3 = 20/40 (Acceptable)

Priority issues:
[P0] #scheduleDialog and #queueModal are nested inside #portalWrapper, which hideAll() sets display:none when the dashboard shows (site.js:185, Index.cshtml:182/214). SET TIME & CONFIRM / CHANGE TIME open an invisible modal; page goes inert; polling pauses. Fix: move both to direct children of body. (harden)
[P1] Walk-in ticket number exists only in alert() then showWelcome() (site.js:1247-1249). Phone users without a printer lose it. Fix: on-screen W-xx success state like ON-xx modal; disable submit in flight. (harden/onboard)
[P1] 5s innerHTML rebuild of queue tables destroys focus and shifts rows under the pointer; all state changes via alert/prompt/confirm; CALL is instant SERVED with no undo or double-click guard. (harden/clarify)
[P1] Accessibility & contrast: 37 true-positive low-contrast hits (#94a3b8, #cbd5e1 placeholders 1.5:1, #888, #999); 168 of ~215 labels unassociated; outline:none without replacement; hover-only sidebar labels; queueModal not a dialog; 3 skipped headings. (audit)
[P1] Patient copy/legibility: contradictory "receptionist will call you" vs "please contact the clinic"; 0.75rem caps labels; centred inputs; no Filipino; Admin Login on patient screen; extra ENTER splash. (clarify/typeset)
[P2] Visual system: no tokens, 66 hex values, 3 button systems, 127 inline styles, emoji nav, unloaded Font Awesome, template leftovers (QuickMend1 title, Privacy placeholder, dev-mode Error page), side-stripe and border-top accent cards. (document/polish)
[P2] Monitor: no call cue, 0.85rem secondary text, device-clock date, no lane/priority badge, eyebrow chip over h1. (adapt/delight)

Detector: 55 findings (low-contrast 38, border-accent-on-rounded 4, skipped-heading 3, cramped-padding 3, wide-tracking 2, pulsing-dot 2, hero-eyebrow 1, side-tab 1, nested-cards 1); ~46 true, ~9 false positive. Detector silently skips .cshtml — scanned via .html copies.
