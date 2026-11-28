// Shared in-page feedback, replacing the browser's alert / confirm / prompt.
//
//   notify(message, tone?, options?)   -> non-blocking message, read out by
//                                         screen readers. tone: 'info' |
//                                         'success' | 'error'. options.action
//                                         = { label, run } adds one button.
//   askConfirm(options)                -> Promise<{ reason, value } | null>
//       title, message, confirmLabel, cancelLabel, danger (red button),
//       reasons: ['No answer', ...]  quick-pick reasons (adds "Other")
//       reasonRequired: true         a reason must be chosen or typed
//       input: { label, type, minLength, autocomplete, help }  one text field
//
// Both are plain DOM; the dialog uses <dialog> so focus is trapped, Esc
// cancels, and focus returns to the button that opened it.
(function () {
    function el(tag, attrs, text) {
        const node = document.createElement(tag);
        Object.entries(attrs || {}).forEach(([k, v]) => {
            if (v === false || v === null || v === undefined) return;
            if (k === 'class') node.className = v;
            else node.setAttribute(k, v === true ? '' : v);
        });
        if (text !== undefined) node.textContent = text;
        return node;
    }

    let region = null;
    function toastRegion() {
        if (region && document.body.contains(region)) return region;
        region = el('div', { class: 'toast-region', role: 'status', 'aria-live': 'polite' });
        document.body.appendChild(region);
        return region;
    }

    window.notify = function notify(message, tone, options) {
        tone = tone || 'info';
        options = options || {};
        const host = toastRegion();
        const toast = el('div', { class: `toast toast-${tone}` });
        if (tone === 'error') toast.setAttribute('role', 'alert');
        toast.appendChild(el('p', { class: 'toast-text' }, String(message)));
        let timer = null;
        const close = () => { clearTimeout(timer); toast.remove(); };
        if (options.action) {
            const act = el('button', { type: 'button', class: 'toast-action' }, options.action.label);
            act.addEventListener('click', () => { close(); options.action.run(); });
            toast.appendChild(act);
        }
        const dismiss = el('button', { type: 'button', class: 'toast-close', 'aria-label': 'Dismiss message' }, '×');
        dismiss.addEventListener('click', close);
        toast.appendChild(dismiss);
        host.appendChild(toast);
        // Errors stay until dismissed or replaced; others fade after a while.
        const ms = options.duration ?? (tone === 'error' ? 12000 : options.action ? 10000 : 5000);
        if (ms > 0) timer = setTimeout(close, ms);
        while (host.children.length > 3) host.firstElementChild.remove();
        return close;
    };

    // Read-only panel (e.g. a ticket's history). bodyHtml must already be escaped.
    window.showPanel = function showPanel(title, bodyHtml) {
        const opener = document.activeElement;
        const dlg = el('dialog', { class: 'ask-dialog ask-panel', 'aria-labelledby': 'panelTitle' });
        dlg.appendChild(el('h2', { id: 'panelTitle', class: 'ask-title' }, title));
        const body = el('div', { class: 'ask-panel-body' });
        body.innerHTML = bodyHtml;
        dlg.appendChild(body);
        const actions = el('div', { class: 'ask-actions' });
        const close = el('button', { type: 'button', class: 'btn btn-primary' }, 'Close');
        actions.appendChild(close);
        dlg.appendChild(actions);
        document.body.appendChild(dlg);
        const done = () => {
            if (dlg.open) dlg.close();
            dlg.remove();
            if (opener && document.body.contains(opener)) opener.focus();
        };
        close.addEventListener('click', done);
        dlg.addEventListener('cancel', e => { e.preventDefault(); done(); });
        dlg.showModal();
        close.focus();
    };

    window.askConfirm = function askConfirm(opts) {
        opts = opts || {};
        return new Promise(resolve => {
            const opener = document.activeElement;
            const dlg = el('dialog', { class: 'ask-dialog', 'aria-labelledby': 'askTitle', 'aria-describedby': 'askMessage' });
            const form = el('form', { method: 'dialog', class: 'ask-form', novalidate: true });
            form.appendChild(el('h2', { id: 'askTitle', class: 'ask-title' }, opts.title || 'Are you sure?'));
            if (opts.message) form.appendChild(el('p', { id: 'askMessage', class: 'ask-message' }, opts.message));

            let chosenReason = null;
            let otherInput = null;
            if (opts.reasons && opts.reasons.length) {
                const group = el('fieldset', { class: 'ask-reasons' });
                group.appendChild(el('legend', { class: 'ask-label' }, opts.reasonRequired ? 'Reason' : 'Reason (optional)'));
                const options = [...opts.reasons, 'Other'];
                options.forEach((r, i) => {
                    const id = `askReason${i}`;
                    const wrap = el('label', { class: 'ask-reason', for: id });
                    const radio = el('input', { type: 'radio', name: 'askReason', id, value: r });
                    radio.addEventListener('change', () => {
                        chosenReason = r;
                        if (otherInput) otherInput.hidden = r !== 'Other';
                        if (r === 'Other' && otherInput) otherInput.focus();
                        error.textContent = '';
                    });
                    wrap.appendChild(radio);
                    wrap.appendChild(el('span', {}, r));
                    group.appendChild(wrap);
                });
                otherInput = el('input', { type: 'text', class: 'form-input ask-other', maxlength: '200', 'aria-label': 'Other reason', placeholder: 'Type the reason', hidden: true });
                group.appendChild(otherInput);
                form.appendChild(group);
            }

            let valueInput = null;
            if (opts.input) {
                const id = 'askInput';
                form.appendChild(el('label', { class: 'ask-label', for: id }, opts.input.label || 'Value'));
                valueInput = el('input', {
                    id, class: 'form-input', type: opts.input.type || 'text',
                    autocomplete: opts.input.autocomplete || 'off',
                    minlength: opts.input.minLength ? String(opts.input.minLength) : null,
                    maxlength: opts.input.maxLength ? String(opts.input.maxLength) : null,
                    list: opts.input.suggestions ? 'askInputList' : null,
                    'aria-describedby': opts.input.help ? 'askInputHelp' : null
                });
                if (opts.input.value) valueInput.value = opts.input.value;
                form.appendChild(valueInput);
                // Optional suggestions (e.g. existing room names); any value is still allowed.
                if (opts.input.suggestions) {
                    const list = el('datalist', { id: 'askInputList' });
                    opts.input.suggestions.forEach(s => list.appendChild(el('option', { value: s })));
                    form.appendChild(list);
                }
                if (opts.input.help) form.appendChild(el('p', { id: 'askInputHelp', class: 'ask-help' }, opts.input.help));
            }

            const error = el('p', { class: 'ask-error', role: 'alert' });
            form.appendChild(error);

            const actions = el('div', { class: 'ask-actions' });
            const cancel = el('button', { type: 'button', class: 'btn btn-quiet' }, opts.cancelLabel || 'Go back');
            const ok = el('button', { type: 'submit', class: `btn ${opts.danger ? 'btn-danger' : 'btn-primary'}` }, opts.confirmLabel || 'Confirm');
            actions.appendChild(cancel);
            actions.appendChild(ok);
            form.appendChild(actions);
            dlg.appendChild(form);
            document.body.appendChild(dlg);

            let settled = false;
            const finish = result => {
                if (settled) return;
                settled = true;
                if (dlg.open) dlg.close();
                dlg.remove();
                if (opener && typeof opener.focus === 'function' && document.body.contains(opener)) opener.focus();
                resolve(result);
            };
            cancel.addEventListener('click', () => finish(null));
            dlg.addEventListener('cancel', e => { e.preventDefault(); finish(null); });
            form.addEventListener('submit', e => {
                e.preventDefault();
                let reason = chosenReason === 'Other' ? (otherInput.value.trim() || null) : chosenReason;
                if (opts.reasons && opts.reasonRequired && !reason) {
                    error.textContent = chosenReason === 'Other' ? 'Type the reason.' : 'Choose a reason.';
                    return;
                }
                let value = null;
                if (valueInput) {
                    value = valueInput.value;
                    const min = opts.input.minLength || 0;
                    if (value.length < min) {
                        error.textContent = opts.input.tooShort || `Enter at least ${min} characters.`;
                        valueInput.focus();
                        return;
                    }
                }
                finish({ reason, value });
            });

            dlg.showModal();
            (valueInput || (opts.danger ? cancel : ok)).focus();
        });
    };
})();
