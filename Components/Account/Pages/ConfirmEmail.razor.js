const authChannelName = 'bitsprint-auth';
const confirmedStorageKey = 'bitsprint.emailConfirmedAt';

function notifyEmailConfirmed() {
    if (typeof BroadcastChannel !== 'undefined') {
        try {
            const channel = new BroadcastChannel(authChannelName);
            channel.postMessage({ type: 'bitsprint-email-confirmed' });
            channel.close();
        } catch {
            // Ignore restricted browser contexts.
        }
    }

    try {
        window.localStorage.setItem(confirmedStorageKey, String(Date.now()));
    } catch {
        // Ignore restricted storage contexts.
    }
}

function checkConfirmationPage() {
    if (document.querySelector('[data-confirm-broadcast="true"]')) {
        notifyEmailConfirmed();
    }
}

checkConfirmationPage();
if (window.Blazor && typeof window.Blazor.addEventListener === 'function') {
    window.Blazor.addEventListener('enhancedload', checkConfirmationPage);
}
