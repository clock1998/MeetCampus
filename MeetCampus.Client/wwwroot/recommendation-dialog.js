export function open(dialog) {
    const keepFocusInside = event => {
        if (event.key !== 'Tab') return;
        const buttons = Array.from(dialog.querySelectorAll('button:not([disabled]), a[href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'))
            .filter(element => element.getClientRects().length > 0);
        if (buttons.length === 0) return;
        const first = buttons[0];
        const last = buttons[buttons.length - 1];
        if (event.shiftKey && document.activeElement === first) {
            event.preventDefault();
            last.focus();
        } else if (!event.shiftKey && document.activeElement === last) {
            event.preventDefault();
            first.focus();
        }
    };
    dialog.showModal();
    dialog.addEventListener('keydown', keepFocusInside);
    dialog.addEventListener('close', () => dialog.removeEventListener('keydown', keepFocusInside), { once: true });
}

export function close(dialog) {
    dialog.close();
}
