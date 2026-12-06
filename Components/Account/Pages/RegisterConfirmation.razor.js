const authChannelName = 'bitsprint-auth';
const confirmedStorageKey = 'bitsprint.emailConfirmedAt';

if (!customElements.get('register-confirmation-sync')) {
    customElements.define('register-confirmation-sync', class extends HTMLElement {
        #channel = null;
        #onStorage = (event) => {
            if (event.key === confirmedStorageKey && event.newValue) {
                this.#markConfirmed();
            }
        };

        connectedCallback() {
            if (typeof BroadcastChannel !== 'undefined') {
                try {
                    this.#channel = new BroadcastChannel(authChannelName);
                    this.#channel.addEventListener('message', (event) => {
                        if (event.data?.type === 'bitsprint-email-confirmed') {
                            this.#markConfirmed();
                        }
                    });
                } catch {
                    this.#channel = null;
                }
            }

            window.addEventListener('storage', this.#onStorage);
        }

        disconnectedCallback() {
            if (this.#channel) {
                this.#channel.close();
                this.#channel = null;
            }
            window.removeEventListener('storage', this.#onStorage);
        }

        #markConfirmed() {
            const status = this.querySelector('[data-confirmation-sync-status]');
            if (status) {
                status.className = 'alert alert-success';
                status.setAttribute('role', 'status');
                status.textContent = 'Email confirmed! You can now sign in.';
            }

            const loginLink = this.querySelector('[data-confirmation-login-link]');
            if (loginLink) {
                loginLink.className = 'btn btn-success';
            }

            const resendForm = document.querySelector('[data-resend-confirmation-form]');
            if (resendForm) {
                resendForm.hidden = true;
            }
        }
    });
}
