const browserSupportsPasskeys =
    typeof navigator.credentials !== 'undefined' &&
    typeof window.PublicKeyCredential !== 'undefined' &&
    typeof window.PublicKeyCredential.parseCreationOptionsFromJSON === 'function' &&
    typeof window.PublicKeyCredential.parseRequestOptionsFromJSON === 'function';

async function fetchWithErrorHandling(url, options = {}) {
    const response = await fetch(url, {
        credentials: 'include',
        ...options
    });
    if (!response.ok) {
        throw new Error('Could not start the passkey request. Please try again.');
    }
    return response;
}

async function createCredential(signal) {
    const optionsResponse = await fetchWithErrorHandling('/Account/PasskeyCreationOptions', {
        method: 'POST',
        signal,
    });
    const optionsJson = await optionsResponse.json();
    const options = PublicKeyCredential.parseCreationOptionsFromJSON(optionsJson);
    return await navigator.credentials.create({ publicKey: options, signal });
}

const maxCredentialDescriptors = 64;

customElements.define('passkey-submit', class extends HTMLElement {
    static formAssociated = true;

    connectedCallback() {
        this.internals = this.attachInternals();
        this.attrs = {
            operation: this.getAttribute('operation'),
            name: this.getAttribute('name'),
            emailName: this.getAttribute('email-name'),
        };

        this.internals.form.addEventListener('submit', (event) => {
            if (event.submitter?.name === '__passkeySubmit') {
                event.preventDefault();
                this.obtainAndSubmitCredential();
            }
        });

        this.tryAutofillPasskey();
    }

    disconnectedCallback() {
        this.abortController?.abort();
    }

    getEmail() {
        return this.attrs.operation === 'Request'
            ? new FormData(this.internals.form).get(this.attrs.emailName) ?? ''
            : '';
    }

    async requestCredential(email, mediation, signal) {
        const optionsResponse = await fetchWithErrorHandling('/Account/PasskeyRequestOptions', {
            method: 'POST',
            body: new URLSearchParams({ email }),
            signal,
        });
        const options = PublicKeyCredential.parseRequestOptionsFromJSON(await optionsResponse.json());
        const credentials = options.allowCredentials;
        if (!credentials || credentials.length <= maxCredentialDescriptors) {
            return await navigator.credentials.get({ publicKey: options, mediation, signal });
        }

        // Let the user start each browser prompt. Conditional autofill cannot
        // use non-discoverable credentials and would only see one batch.
        if (mediation === 'conditional') {
            return null;
        }

        const batch = this.retryBatch?.email === email ? this.retryBatch.index : 0;
        const batchCount = Math.ceil(credentials.length / maxCredentialDescriptors);
        const start = (batch % batchCount) * maxCredentialDescriptors;
        options.allowCredentials = credentials.slice(start, start + maxCredentialDescriptors);

        try {
            return await navigator.credentials.get({ publicKey: options, signal });
        } catch (error) {
            if (!signal.aborted && email === this.getEmail() && error.name === 'NotAllowedError') {
                this.retryBatch = { email, index: batch + 1 };
                this.querySelector('[role="status"]').textContent = 'Try again to check your other passkeys.';
                return null;
            }
            throw error;
        }
    }

    async obtainCredential(email, useConditionalMediation, signal) {
        if (!browserSupportsPasskeys) {
            throw new Error('Some passkey features are missing. Please update your browser.');
        }

        if (this.attrs.operation === 'Create') {
            return await createCredential(signal);
        } else if (this.attrs.operation === 'Request') {
            const mediation = useConditionalMediation ? 'conditional' : undefined;
            return await this.requestCredential(email, mediation, signal);
        } else {
            throw new Error(`Unknown passkey operation '${this.attrs.operation}'.`);
        }
    }

    async obtainAndSubmitCredential(useConditionalMediation = false) {
        this.abortController?.abort();
        this.abortController = new AbortController();
        const signal = this.abortController.signal;
        const formData = new FormData();
        const email = this.getEmail();
        if (!useConditionalMediation && this.attrs.operation === 'Request') {
            this.querySelector('[role="status"]').textContent = '';
        }
        try {
            const credential = await this.obtainCredential(email, useConditionalMediation, signal);
            if (credential === null) {
                return;
            }
            const credentialJson = JSON.stringify(credential);
            formData.append(`${this.attrs.name}.CredentialJson`, credentialJson);
        } catch (error) {
            if (error.name === 'AbortError') {
                // The user explicitly canceled the operation - return without error.
                return;
            }
            if (useConditionalMediation) {
                return;
            }
            const errorMessage = error.name === 'NotAllowedError'
                ? 'No passkey was provided by the authenticator.'
                : error.message;
            formData.append(`${this.attrs.name}.Error`, errorMessage);
        }
        if (signal.aborted || email !== this.getEmail()) {
            return;
        }
        this.internals.setFormValue(formData);
        this.internals.form.submit();
    }

    async tryAutofillPasskey() {
        if (browserSupportsPasskeys && this.attrs.operation === 'Request' && await PublicKeyCredential.isConditionalMediationAvailable?.()) {
            await this.obtainAndSubmitCredential(/* useConditionalMediation */ true);
        }
    }
});
