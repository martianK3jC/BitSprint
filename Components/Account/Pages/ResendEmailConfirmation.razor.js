const storageKey = 'bitsprint.resendCooldownUntil';
const defaultDurationSeconds = 60;
const tickIntervalMs = 250;

function readStoredExpiry() {
    try {
        const raw = window.sessionStorage.getItem(storageKey);
        if (!raw || !/^\d+$/.test(raw)) {
            return { available: true, value: null };
        }
        const value = Number.parseInt(raw, 10);
        return { available: true, value: Number.isSafeInteger(value) ? value : null };
    } catch {
        return { available: false, value: null };
    }
}

function writeStoredExpiry(expiresAt) {
    try {
        window.sessionStorage.setItem(storageKey, String(expiresAt));
    } catch {
        // Ignore storage restrictions; the in-memory countdown still runs on this page.
    }
}

function clearStoredExpiry() {
    try {
        window.sessionStorage.removeItem(storageKey);
    } catch {
        // Ignore storage restrictions.
    }
}

if (!customElements.get('resend-cooldown')) {
    customElements.define('resend-cooldown', class extends HTMLElement {
        static observedAttributes = ['data-start-cooldown'];

        #button = null;
        #announcement = null;
        #form = null;
        #defaultLabel = null;
        #expiresAt = null;
        #lastDisplayedSeconds = null;
        #wasActive = false;
        #timerId = null;

        #onSubmit = (event) => {
            if (this.#remainingSeconds() > 0) {
                event.preventDefault();
            }
        };

        #onPageShow = (event) => {
            if (!event.persisted) {
                return;
            }
            this.#syncFromState(false);
        };

        #onEnhancedLoad = () => {
            this.#button = this.querySelector('[data-cooldown-button]');
            this.#announcement = this.querySelector('[data-cooldown-announcement]');
            this.#lastDisplayedSeconds = null;
            this.#syncFromState(this.getAttribute('data-start-cooldown') === 'true');
        };

        connectedCallback() {
            this.#button = this.querySelector('[data-cooldown-button]');
            this.#announcement = this.querySelector('[data-cooldown-announcement]');
            this.#form = this.#button?.form ?? this.closest('form');
            if (this.#defaultLabel === null) {
                this.#defaultLabel = this.#button?.textContent?.trim() || 'Resend';
            }

            this.#form?.addEventListener('submit', this.#onSubmit);
            window.addEventListener('pageshow', this.#onPageShow);
            window.Blazor?.addEventListener?.('enhancedload', this.#onEnhancedLoad);

            this.#syncFromState(this.getAttribute('data-start-cooldown') === 'true');
        }

        attributeChangedCallback(name, oldValue, newValue) {
            if (name === 'data-start-cooldown' && oldValue !== newValue && this.isConnected && newValue === 'true') {
                this.#syncFromState(true);
            }
        }

        disconnectedCallback() {
            this.#stopTimer();
            this.#form?.removeEventListener('submit', this.#onSubmit);
            window.removeEventListener('pageshow', this.#onPageShow);
            window.Blazor?.removeEventListener?.('enhancedload', this.#onEnhancedLoad);
        }

        #durationSeconds() {
            const parsed = Number.parseInt(this.getAttribute('data-duration-seconds') ?? '', 10);
            return Number.isSafeInteger(parsed) && parsed > 0 ? parsed : defaultDurationSeconds;
        }

        #syncFromState(startFresh) {
            const durationSeconds = this.#durationSeconds();
            const durationMs = durationSeconds * 1000;
            const now = Date.now();

            if (startFresh) {
                this.#expiresAt = now + durationMs;
                writeStoredExpiry(this.#expiresAt);
                this.#wasActive = true;
                this.#announce(`You can request another confirmation link in ${durationSeconds} seconds.`);
            } else {
                const stored = readStoredExpiry();
                if (stored.available) {
                    if (stored.value !== null && stored.value > now) {
                        const clamped = Math.min(stored.value, now + durationMs);
                        if (clamped !== stored.value) {
                            writeStoredExpiry(clamped);
                        }
                        this.#expiresAt = clamped;
                        this.#wasActive = true;
                    } else {
                        if (stored.value !== null) {
                            clearStoredExpiry();
                        }
                        this.#expiresAt = null;
                    }
                } else if (this.#expiresAt !== null && this.#expiresAt > now) {
                    this.#expiresAt = Math.min(this.#expiresAt, now + durationMs);
                    this.#wasActive = true;
                } else {
                    this.#expiresAt = null;
                }
            }

            this.#lastDisplayedSeconds = null;
            const remaining = this.#render();
            if (remaining > 0) {
                this.#startTimer();
            }
        }

        #remainingSeconds() {
            if (this.#expiresAt === null) {
                return 0;
            }
            const remainingMs = this.#expiresAt - Date.now();
            return remainingMs > 0 ? Math.min(Math.ceil(remainingMs / 1000), this.#durationSeconds()) : 0;
        }

        #startTimer() {
            if (this.#timerId !== null) {
                return;
            }
            this.#timerId = window.setInterval(() => {
                this.#render();
            }, tickIntervalMs);
        }

        #stopTimer() {
            if (this.#timerId !== null) {
                window.clearInterval(this.#timerId);
                this.#timerId = null;
            }
        }

        #render() {
            const remaining = this.#remainingSeconds();
            const expectedLabel = remaining > 0 ? `${this.#defaultLabel} in ${remaining}s` : this.#defaultLabel;
            const buttonInSync = !this.#button || (this.#button.disabled === (remaining > 0) && this.#button.textContent === expectedLabel);
            if (remaining === this.#lastDisplayedSeconds && buttonInSync) {
                if (remaining <= 0) {
                    this.#stopTimer();
                }
                return remaining;
            }
            this.#lastDisplayedSeconds = remaining;

            if (remaining > 0) {
                if (this.#button) {
                    this.#button.disabled = true;
                    this.#button.textContent = `${this.#defaultLabel} in ${remaining}s`;
                }
                return remaining;
            }

            this.#stopTimer();
            this.#expiresAt = null;
            clearStoredExpiry();
            if (this.#button) {
                this.#button.disabled = false;
                this.#button.textContent = this.#defaultLabel;
            }
            if (this.#wasActive) {
                this.#wasActive = false;
                this.#announce('You can request another confirmation link now.');
            }
            return 0;
        }

        #announce(text) {
            if (this.#announcement) {
                this.#announcement.textContent = text;
            }
        }
    });
}
