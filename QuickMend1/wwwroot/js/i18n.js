// Patient-screen language (English / Filipino) and label wiring.
//
// Only the patient-facing screens are translated: the choice screen, both
// registration forms and the ticket dialog. Staff screens stay in English.
// The Filipino text should be reviewed by clinic staff before real use.
//
//   t(key, vars)   -> dynamic text in the current language ("{n}" placeholders)
(function () {
    const STATIC = [
        // [selector, Filipino text]  (English is read from the page itself)
        ['#choiceState .prompt-text', 'Ano ang maitutulong namin ngayon?'],
        ['.choice-btn-walkin', 'Nasa klinika na ako'],
        ['.choice-btn-walkin span', 'Pumila para sa araw na ito at kunin ang iyong numero.'],
        ['#choiceState .choice-btn:not(.choice-btn-walkin)', 'Magplano ng pagbisita'],
        ['#choiceState .choice-btn:not(.choice-btn-walkin) span', 'Pumili ng araw. Tatawagan ka ng receptionist para pagkasunduan ang oras.'],
        ['#walkInKioskNote', 'Para makapila ngayong araw, gamitin ang registration screen sa reception desk o magtanong sa receptionist. Tinitiyak nito na ang lahat ng nakapila ay nasa klinika na.'],
        ['[data-i18n="walkInTitle"]', 'Pumila ngayong araw'],
        ['[data-i18n="onlineTitle"]', 'Magplano ng pagbisita'],
        ['[data-i18n="onlineNotice"]', 'Ito ay kahilingan pa lamang, hindi pa appointment. Tatawagan ka ng receptionist sa numerong ibibigay mo para pagkasunduan ang oras. Sa araw ng pagbisita, mag-check in sa reception desk pagdating mo.'],
        ['#walkInFormState .form-hint, #onlineFormState .form-hint', ' Kailangang sagutan'],
        ['.portal-card label[for$="LastName"]', 'Apelyido '],
        ['.portal-card label[for$="FirstName"]', 'Pangalan '],
        ['.portal-card label[for$="MiddleName"]', 'Gitnang pangalan'],
        ['.portal-card label[for$="Dob"]', 'Petsa ng kapanganakan '],
        ['.portal-card label[for="walkInAge"], .portal-card label[for="onlineAge"]', 'Edad'],
        ['.portal-card label[for$="Gender"]', 'Kasarian '],
        ['.portal-card label[for$="Type"]', 'Uri ng pasyente '],
        ['.portal-card label[for$="Contact"]', 'Numero ng cellphone '],
        ['.portal-card label[for$="Address"]', 'Tirahan '],
        ['.portal-card label[for$="Reason"]', 'Dahilan ng pagbisita '],
        ['.portal-card label[for="onlineDate"]', 'Petsa ng pagbisita '],
        ['#walkInContactHelp, #onlineContactHelp', '11 numero na nagsisimula sa 09.'],
        ['#registrationForm .registration-submit', 'Kunin ang aking numero'],
        ['#onlineRegistrationForm .registration-submit', 'Ipadala ang kahilingan'],
        ['#walkInFormState .back-link, #onlineFormState .back-link', '← Bumalik'],
        ['.portal-card option[value="Regular"]', 'Regular'],
        ['.portal-card option[value="Senior Citizen"]', 'Senior Citizen (60 pataas)'],
        ['.portal-card option[value="PWD"]', 'PWD (may kapansanan)'],
        ['.portal-card option[value="Pregnant"]', 'Buntis'],
        ['.portal-card option[value="Male"]', 'Lalaki'],
        ['.portal-card option[value="Female"]', 'Babae'],
        ['#walkInGender option[value=""], #onlineGender option[value=""]', 'Pumili'],
        ['#ticketDialogDone', 'Tapos na'],
        ['#staffAccess .link-btn', 'Para sa staff: mag-sign in']
    ];

    const DYNAMIC = {
        en: {
            next: 'You are next in line.',
            ahead: 'Patients ahead of you: {n}',
            waitHere: 'Please wait in the waiting area and watch the screen for your number.',
            walkInKind: 'Walk-in ticket',
            requestKind: 'Visit request received',
            requestedDate: 'Requested date: {d}',
            willCall: 'The receptionist will call you at {c} to agree on a time. Your visit is confirmed only after that call.',
            checkInOnDay: 'On the day, check in at the reception desk when you arrive.',
            showId: 'Show your {what} at the reception desk so your priority can be applied.',
            bringId: 'Bring your {what} so your priority can be applied.',
            prenatal: 'prenatal record',
            idOf: '{c} ID',
            printAgain: 'Print again',
            printRequest: 'Print request'
        },
        fil: {
            next: 'Ikaw na ang susunod.',
            ahead: 'Bilang ng nauuna sa iyo: {n}',
            waitHere: 'Maghintay sa waiting area at abangan ang iyong numero sa screen.',
            walkInKind: 'Walk-in na tiket',
            requestKind: 'Natanggap ang kahilingan',
            requestedDate: 'Hiniling na petsa: {d}',
            willCall: 'Tatawagan ka ng receptionist sa {c} para pagkasunduan ang oras. Kumpirmado lamang ang pagbisita pagkatapos ng tawag na iyon.',
            checkInOnDay: 'Sa araw ng pagbisita, mag-check in sa reception desk pagdating mo.',
            showId: 'Ipakita ang iyong {what} sa reception desk para mailapat ang priority.',
            bringId: 'Dalhin ang iyong {what} para mailapat ang priority.',
            prenatal: 'prenatal record',
            idOf: '{c} ID',
            printAgain: 'I-print muli',
            printRequest: 'I-print ang kahilingan'
        }
    };

    let lang = 'en';
    try { lang = localStorage.getItem('quickmend_lang') === 'fil' ? 'fil' : 'en'; } catch (e) { /* storage unavailable */ }

    window.t = function t(key, vars) {
        let text = (DYNAMIC[lang] && DYNAMIC[lang][key]) || DYNAMIC.en[key] || key;
        Object.entries(vars || {}).forEach(([k, v]) => { text = text.replace('{' + k + '}', v); });
        return text;
    };

    // Replace only an element's first text node, so nested marks such as the
    // required "*" and the button's description <span> stay intact.
    function firstText(el) {
        for (const node of el.childNodes) if (node.nodeType === 3 && node.textContent.trim()) return node;
        return null;
    }

    function apply() {
        STATIC.forEach(([selector, fil]) => {
            document.querySelectorAll(selector).forEach(el => {
                const node = el.tagName === 'OPTION' ? null : firstText(el);
                if (el.tagName === 'OPTION') {
                    if (!el.hasAttribute('value')) el.setAttribute('value', el.value); // keep the submitted value in English
                    if (el.dataset.en === undefined) el.dataset.en = el.textContent;
                    el.textContent = lang === 'fil' ? fil : el.dataset.en;
                    return;
                }
                if (!node) return;
                if (el.dataset.en === undefined) el.dataset.en = node.textContent;
                node.textContent = lang === 'fil' ? fil : el.dataset.en;
            });
        });
        document.documentElement.lang = lang === 'fil' ? 'fil' : 'en';
        document.querySelectorAll('.lang-toggle button').forEach(b => b.setAttribute('aria-pressed', String(b.dataset.lang === lang)));
    }

    window.setLanguage = function setLanguage(next) {
        lang = next === 'fil' ? 'fil' : 'en';
        try { localStorage.setItem('quickmend_lang', lang); } catch (e) { /* storage unavailable */ }
        apply();
    };

    // Every form field gets a programmatic label. Many clinical-form labels
    // sit next to their field without a for="" link; connect them here so
    // screen readers announce the label and clicking it focuses the field.
    let autoId = 0;
    function linkOrphanLabels() {
        document.querySelectorAll('label:not([for])').forEach(label => {
            if (label.querySelector('input, select, textarea')) return; // wraps its control already
            let field = label.nextElementSibling;
            while (field && !field.matches('input, select, textarea') && !field.querySelector('input, select, textarea')) {
                if (field.tagName === 'LABEL') { field = null; break; }
                field = field.nextElementSibling;
            }
            if (field && !field.matches('input, select, textarea')) field = field.querySelector('input, select, textarea');
            if (!field) {
                const controls = label.parentElement ? label.parentElement.querySelectorAll('input, select, textarea') : [];
                if (controls.length === 1) field = controls[0];
            }
            if (!field || field.type === 'radio' || field.type === 'checkbox') return;
            if (!field.id) field.id = 'qm-field-' + (++autoId);
            label.htmlFor = field.id;
        });
    }

    document.addEventListener('DOMContentLoaded', () => {
        linkOrphanLabels();
        document.querySelectorAll('.lang-toggle button').forEach(b => b.addEventListener('click', () => setLanguage(b.dataset.lang)));
        apply();
    });
})();
