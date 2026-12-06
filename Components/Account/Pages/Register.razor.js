const passwordRules = [
    { key: 'length', check: (value) => value.length >= 6 },
    { key: 'upper', check: (value) => /[A-Z]/.test(value) },
    { key: 'lower', check: (value) => /[a-z]/.test(value) },
    { key: 'digit', check: (value) => /[0-9]/.test(value) },
    { key: 'nonAlphanumeric', check: (value) => /[^a-zA-Z0-9]/.test(value) },
];

if (!customElements.get('password-checklist')) {
    customElements.define('password-checklist', class extends HTMLElement {
        #input = null;
        #onInput = () => this.#update();
        #onEnhancedLoad = () => {
            const inputId = this.getAttribute('data-input-id') || 'Input.Password';
            const nextInput = document.getElementById(inputId);
            if (nextInput !== this.#input) {
                this.#input?.removeEventListener('input', this.#onInput);
                this.#input = nextInput;
                this.#input?.addEventListener('input', this.#onInput);
            }
            this.#update();
        };

        connectedCallback() {
            const inputId = this.getAttribute('data-input-id') || 'Input.Password';
            this.#input = document.getElementById(inputId);
            this.#input?.addEventListener('input', this.#onInput);
            window.Blazor?.addEventListener?.('enhancedload', this.#onEnhancedLoad);
            this.#update();
        }

        disconnectedCallback() {
            this.#input?.removeEventListener('input', this.#onInput);
            window.Blazor?.removeEventListener?.('enhancedload', this.#onEnhancedLoad);
            this.#input = null;
        }

        #update() {
            const value = this.#input?.value ?? '';
            for (const rule of passwordRules) {
                const item = this.querySelector(`[data-rule="${rule.key}"]`);
                if (!item) {
                    continue;
                }
                const met = value.length > 0 && rule.check(value);
                item.setAttribute('data-met', met ? 'true' : 'false');
                item.classList.toggle('text-success', met);
                item.classList.toggle('text-muted', !met);
                const icon = item.querySelector('[data-rule-icon]');
                if (icon) {
                    icon.textContent = met ? '✓' : '○';
                }
            }
        }
    });
}
