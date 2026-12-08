const assert = require('node:assert/strict');
const { createServer } = require('node:http');
const { connect } = require('node:net');
const playwright = require(process.env.BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE);

const [backendPort, phase] = process.argv.slice(2);
const hostname = 'release.example.invalid';
const origin = `https://${hostname}`;
const password = 'Offline.Public-Test1!';
const project = 'Public browser project';
const assignment = 'Public browser assignment';
const otherAssignment = 'Second private assignment';
const task = 'Public browser task';
const milestone = 'Public browser milestone';
const proxy = createServer((_, response) => response.writeHead(403).end());
proxy.on('connect', (request, socket, head) => {
    if (request.url !== `${hostname}:443`) {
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

// Inspect the actual public username/password mode, not the development fixture.
async function inspectPublicAuth(page, name) {
    const account = name === 'account';
    await page.goto(`${origin}/Account/${account ? 'Manage' : name === 'login' ? 'Login' : 'Register'}`);
    if (account) {
        await page.getByRole('heading', { name: 'Profile', exact: true }).waitFor();
        const nav = page.locator('.account-settings-nav');
        for (const route of ['Email', 'TwoFactorAuthentication', 'Passkeys', 'ExternalLogins']) {
            assert.equal(await nav.locator(`a[href$="/Manage/${route}"]`).count(), 0);
        }
        assert.equal(await nav.locator('a[href$="/Manage/ChangePassword"]').count(), 1);
    } else {
        await page.getByLabel('Username', { exact: true }).waitFor();
        assert.equal(await page.locator('[name="Input.Email"]').count(), 0);
        assert.equal(await page.getByRole('link', { name: 'Resend email confirmation', exact: true }).count(), 0);
        if (name === 'login') {
            assert.equal(await page.getByRole('button', { name: 'Log in with a passkey', exact: true }).count(), 0);
            assert.equal(await page.getByRole('link', { name: 'Forgot your password?', exact: true }).count(), 0);
        }
    }
    const directory = process.env.BITSPRINT_UI_SCREENSHOT_DIR;
    const fs = require('node:fs/promises');
    const path = require('node:path');
    if (directory) await fs.mkdir(directory, { recursive: true });
    for (const width of [320, 390, 768, 1280]) {
        await page.setViewportSize({ width, height: 900 });
        await page.evaluate(async () => {
            await document.fonts.ready;
            await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
        });
        await page.waitForTimeout(350);
        const fits = await page.evaluate(() => Math.max(document.body.scrollWidth,
            document.documentElement.scrollWidth) <= document.documentElement.clientWidth + 1);
        assert.ok(fits, `Public ${name} overflows at ${width}px`);
        if (directory) await page.screenshot({ path: path.join(directory, `public-${name}-${width}.png`),
            fullPage: true, animations: 'disabled' });
    }
    console.log(`Public username/password ${name}: no unused authentication controls; all four widths fit.`);
}

async function register(page, username) {
    await page.goto(origin);
    await page.getByRole('link', { name: 'Create Account', exact: true }).click();
    assert.equal(new URL(page.url()).pathname, '/Account/Register');
    assert.equal(await page.locator('[name="Input.Email"]').count(), 0);
    await page.getByLabel('Username', { exact: true }).fill(username);
    await page.getByLabel('Password', { exact: true }).fill(password);
    await page.getByLabel('Confirm password', { exact: true }).fill(password);
    await page.getByRole('button', { name: 'Register', exact: true }).click();
    await page.waitForURL(`${origin}/app?registered=true`);
    await page.getByRole('heading', { name: 'Dashboard', level: 1 }).waitFor();
    await page.getByText('Account created successfully.', { exact: true }).waitFor();
}

async function signIn(page, username) {
    let negotiateStatus;
    let hubSocket = false;
    page.on('response', response => {
        if (new URL(response.url()).pathname === '/_blazor/negotiate') negotiateStatus = response.status();
    });
    page.on('websocket', socket => {
        if (new URL(socket.url()).pathname === '/_blazor') hubSocket = true;
    });
    await page.goto(`${origin}/Account/Login`);
    assert.equal(await page.locator('[name="Input.Email"]').count(), 0);
    await page.getByLabel('Username', { exact: true }).fill(username);
    await page.getByLabel('Password', { exact: true }).fill(password);
    await page.getByRole('button', { name: 'Log in', exact: true }).click();
    await page.waitForURL(`${origin}/app`);
    await page.getByRole('heading', { name: 'Dashboard', level: 1 }).waitFor();
    const script = await page.locator('script[src*="_framework/blazor.web"]').getAttribute('src');
    const asset = new URL(script, origin);
    assert.equal(asset.origin, origin);
    const result = await page.request.get(asset.href);
    console.log(`Dashboard Blazor script ${asset.pathname}: ${result.status()}`);
    if (phase === 'probe-missing') {
        assert.equal(result.status(), 404);
        await assert.rejects(page.waitForResponse(response => new URL(response.url()).pathname === '/_blazor/negotiate', { timeout: 1500 }),
            { name: 'TimeoutError' });
        assert.equal(negotiateStatus, undefined);
        assert.equal(hubSocket, false);
        console.log('No SignalR negotiation or WebSocket observed after the dashboard loaded.');
        return;
    }
    assert.equal(result.status(), 200);
    assert.match(result.headers()['content-type'], /javascript/i);
    assert.ok((await result.body()).length > 0);
    if (negotiateStatus === undefined) {
        negotiateStatus = (await page.waitForResponse(response => new URL(response.url()).pathname === '/_blazor/negotiate')).status();
    }
    assert.equal(negotiateStatus, 200);
    if (!hubSocket) {
        await page.waitForEvent('websocket', socket => new URL(socket.url()).pathname === '/_blazor');
    }
    console.log('SignalR negotiation HTTP 200 and authenticated WebSocket observed.');
    const cookies = await page.context().cookies(origin);
    assert.equal(cookies.some(cookie => cookie.name === '__Host-BitSprint.Candidate'), false);
    const identity = cookies.find(cookie => cookie.name === '.AspNetCore.Identity.Application');
    assert.ok(identity?.secure && identity.httpOnly);
}

async function addWorkItem(page, title, type) {
    await page.getByRole('button', { name: 'New Work Item', exact: true }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByLabel('Title', { exact: true }).fill(title);
    await dialog.getByLabel('Type', { exact: true }).click();
    await page.locator('.mud-popover-open').getByText(type, { exact: true }).click();
    await dialog.getByRole('button', { name: 'Create', exact: true }).click();
    await page.getByText(title, { exact: true }).waitFor();
}

async function openProject(page) {
    const card = page.locator('.mud-card').filter({ has: page.getByText(project, { exact: true }) });
    await card.getByRole('link', { name: 'Open', exact: true }).click();
    await page.getByRole('heading', { name: project, exact: true }).waitFor();
}

async function createWorkspace(page) {
    await page.getByRole('link', { name: 'Work Items', exact: true }).click();
    await addWorkItem(page, project, 'Project');
    await addWorkItem(page, assignment, 'Assignment');
    await openProject(page);
    await page.getByRole('button', { name: 'Create Task', exact: true }).click();
    const dialog = page.getByRole('dialog');
    await dialog.getByLabel('Task Title', { exact: true }).fill(task);
    await dialog.getByRole('button', { name: 'Create Task', exact: true }).click();
    await page.getByText(task, { exact: true }).waitFor();

    await page.getByRole('button', { name: 'Add Milestone', exact: true }).click();
    await dialog.getByLabel('Milestone Title', { exact: true }).fill(milestone);
    const nextWeek = new Date(Date.now() + 7 * 86400000).toISOString().slice(0, 10);
    await dialog.getByLabel('Target Date', { exact: true }).fill(nextWeek);
    await dialog.getByRole('button', { name: 'Add Milestone', exact: true }).click();
    await page.getByText(milestone, { exact: true }).waitFor();
}

async function run() {
    await new Promise(resolve => proxy.listen(0, '127.0.0.1', resolve));
    const engine = (phase === 'create' || phase === 'registration-only') ? playwright.chromium : playwright.firefox;
    const browser = await engine.launch({ proxy: { server: `http://127.0.0.1:${proxy.address().port}` } });
    try {
        const a = await browser.newPage({ ignoreHTTPSErrors: true });
        const b = await browser.newPage({ ignoreHTTPSErrors: true });
        for (const page of [a, b]) page.setDefaultTimeout(12000);
        if (phase === 'registration-only') {
            await inspectPublicAuth(a, 'login');
            await inspectPublicAuth(a, 'register');
            await register(a, 'BrowserStudentA');
            await register(b, 'BrowserStudentB');
            for (const page of [a, b]) {
                const identity = (await page.context().cookies(origin))
                    .find(cookie => cookie.name === '.AspNetCore.Identity.Application');
                assert.ok(identity?.secure && identity.httpOnly);
                const circuit = page.waitForEvent('websocket', socket => new URL(socket.url()).pathname === '/_blazor');
                await page.reload();
                await page.getByRole('heading', { name: 'Dashboard', level: 1 }).waitFor();
                const script = await page.locator('script[src*="_framework/blazor.web"]').getAttribute('src');
                const css = await page.locator('link[href*="MudBlazor.min"][rel="stylesheet"]').getAttribute('href');
                for (const [path, contentType] of [[script, /javascript/i], [css, /text\/css/i]]) {
                    const asset = new URL(path, page.url());
                    assert.equal(asset.origin, origin);
                    const result = await page.request.get(asset.href);
                    assert.equal(result.status(), 200, `Asset ${asset.pathname} must load`);
                    assert.match(result.headers()['content-type'], contentType);
                    assert.ok((await result.body()).length > 0);
                }
                await circuit;
            }
            await inspectPublicAuth(a, 'account');
            console.log('Chromium: both registrations reached Dashboard with authenticated cookies without separate login.');
            return;
        }
        if (phase === 'probe-missing') {
            await register(a, 'BrowserStudentA');
            await signIn(a, 'BrowserStudentA');
            return;
        }
        if (phase === 'create') {
            await a.goto(origin);
            await a.getByRole('link', { name: 'Sign In', exact: true }).first().waitFor();
            assert.equal(await a.locator('meta[name="google-site-verification"]').getAttribute('content'), 'offline-public-launch');
            assert.equal((await a.goto(`${origin}/privacy`)).status(), 200);
            assert.equal((await a.goto(`${origin}/terms`)).status(), 200);
            await register(a, 'BrowserStudentA');
            await register(b, 'BrowserStudentB');
        }

        await signIn(a, 'BrowserStudentA');
        await signIn(b, 'BrowserStudentB');
        if (phase === 'create') {
            await createWorkspace(a);
        } else {
            await a.getByRole('link', { name: 'Work Items', exact: true }).click();
            await a.getByText(assignment, { exact: true }).waitFor();
            await openProject(a);
            await a.getByText(task, { exact: true }).waitFor();
            await a.getByText(milestone, { exact: true }).waitFor();
        }
        const path = a.url();
        await b.getByRole('link', { name: 'Work Items', exact: true }).click();
        if (phase === 'create') {
            await b.getByText('Your workspace is empty', { exact: true }).waitFor();
            await addWorkItem(b, otherAssignment, 'Assignment');
        } else {
            await b.getByText(otherAssignment, { exact: true }).waitFor();
        }
        assert.equal(await b.getByText(project, { exact: true }).count(), 0);
        const otherPath = await b.getByRole('link', { name: 'Open', exact: true }).getAttribute('href');
        assert.equal((await b.goto(path)).status(), 404);
        assert.equal((await a.goto(new URL(otherPath, origin).href)).status(), 404);
        console.log(phase === 'create'
            ? 'Chromium: two public registrations and sign-ins, dashboards, two independent workspaces, project, assignments, task, milestone, and cross-account denial passed.'
            : 'Firefox after app restart: both users signed in, retained their own workspace records, and could not open the other user’s work.');
    } finally {
        await browser.close();
    }
}

run().catch(error => { console.error(error); process.exitCode = 1; }).finally(() => proxy.close());
