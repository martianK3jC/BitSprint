const assert = require('node:assert/strict');
const { createServer } = require('node:http');
const { connect } = require('node:net');
const { firefox } = require(process.env.BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE);

const [host, backendPort] = process.argv.slice(2);
const origin = `https://${host}`;
const foreignOrigin = 'https://foreign.example.invalid';
const access = `${origin}/_candidate/access`;
const login = `${origin}/Account/Login`;
const code = process.env.BITSPRINT_OFFLINE_CANDIDATE_CODE;
const cookieName = '__Host-BitSprint.Candidate';

// Preserve the exact HTTPS origin required by the application while Kestrel uses a dynamic loopback port.
const proxy = createServer((_, response) => response.writeHead(403).end());
proxy.on('connect', (request, socket, head) => {
    if (request.url !== `${host}:443`) {
        socket.end('HTTP/1.1 403 Forbidden\r\n\r\n');
        return;
    }

    const upstream = connect(Number(backendPort), '127.0.0.1', () => {
        socket.write('HTTP/1.1 200 Connection Established\r\n\r\n');
        if (head.length) upstream.write(head);
        socket.pipe(upstream).pipe(socket);
    });
    upstream.on('error', () => socket.destroy());
    socket.on('error', () => upstream.destroy());
    socket.on('close', () => upstream.destroy());
});

async function submit(page) {
    const [response] = await Promise.all([
        page.waitForResponse(response => response.url() === access && response.request().method() === 'POST'),
        page.getByRole('button', { name: 'Continue' }).click()
    ]);
    const headers = await response.request().allHeaders();
    return { status: response.status(), origin: headers.origin, site: headers['sec-fetch-site'] };
}

async function openForm(page) {
    const response = await page.goto(access);
    assert.equal(response.status(), 200);
    return response;
}

async function run() {
    await new Promise(resolve => proxy.listen(0, '127.0.0.1', resolve));
    const browser = await firefox.launch({ proxy: { server: `http://127.0.0.1:${proxy.address().port}` } });
    try {
        const context = await browser.newContext({ ignoreHTTPSErrors: true });
        const page = await context.newPage();
        page.setDefaultTimeout(8000);
        assert.equal((await page.goto(login)).status(), 403);
        const form = await openForm(page);
        await page.getByLabel('Tester access code').fill(code);
        assert.deepEqual(await submit(page), { status: 303, origin, site: 'same-origin' });
        assert.equal(form.headers()['referrer-policy'], 'same-origin');
        const cookie = (await context.cookies(origin)).find(cookie => cookie.name === cookieName);
        assert.ok(cookie, 'Expected a candidate cookie after the tester was admitted');
        assert.ok(cookie.secure && cookie.httpOnly);
        assert.equal(cookie.sameSite, 'Lax');
        assert.equal(cookie.path, '/');
        assert.equal((await page.goto(login)).status(), 200);

        await context.clearCookies();
        await openForm(page);
        await page.getByLabel('Tester access code').fill('invalid-offline-code');
        assert.deepEqual(await submit(page), { status: 403, origin, site: 'same-origin' });

        await openForm(page);
        const tokenField = page.locator('input[type="hidden"]');
        const token = { name: await tokenField.getAttribute('name'), value: await tokenField.inputValue() };
        await tokenField.evaluate(input => input.remove());
        await page.getByLabel('Tester access code').fill(code);
        assert.deepEqual(await submit(page), { status: 403, origin, site: 'same-origin' });

        await page.route(`${foreignOrigin}/`, route => route.fulfill({
            contentType: 'text/html',
            body: '<form method="post"><input name="code"><button>Continue</button></form>'
        }));
        await page.goto(foreignOrigin);
        await page.locator('form').evaluate((form, data) => {
            form.action = data.access;
            form.elements.code.value = data.code;
            const field = document.createElement('input');
            field.type = 'hidden';
            field.name = data.token.name;
            field.value = data.token.value;
            form.append(field);
        }, { access, code, token });
        // The sibling host is same-site, but it is not the approved origin.
        assert.deepEqual(await submit(page), { status: 403, origin: foreignOrigin, site: 'same-site' });
        assert.ok(!(await context.cookies(origin)).some(cookie => cookie.name === cookieName));
        assert.equal((await page.goto(login)).status(), 403);
    } finally {
        await browser.close();
    }
}

run().catch(error => {
    console.error(error);
    process.exitCode = 1;
}).finally(() => proxy.close());
