const assert = require('node:assert/strict');
const { once } = require('node:events');
const { createInterface } = require('node:readline');
const { chromium } = require(process.env.BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE);

const [origin, scenario] = process.argv.slice(2);

async function login(page, owner, destination) {
    const loginUrl = new URL('/Account/Login', origin);
    if (destination) loginUrl.searchParams.set('returnUrl', destination);
    await page.goto(loginUrl.href);
    await page.getByLabel('Email', { exact: true }).fill(owner + '@example.invalid');
    await page.getByLabel('Password', { exact: true }).fill(process.env.BITSPRINT_DASHBOARD_FIXTURE_PASSWORD);
    await page.getByRole('button', { name: 'Log in', exact: true }).click();
    await page.waitForLoadState();
}

function text(page, value) {
    return page.getByText(value, { exact: true });
}

function drawer(page) {
    return page.locator('.mud-navmenu');
}

async function dashboard(page) {
    await drawer(page).getByRole('link', { name: 'Dashboard', exact: true }).click();
    await page.getByRole('heading', { name: 'Dashboard', level: 1 }).waitFor();
}

async function signOut(page) {
    await drawer(page).getByRole('button', { name: 'Sign Out' }).click();
    await page.waitForURL(url => url.pathname === '/');
}

async function verifySummary(page) {
    await login(page, 'dashboard-owner-a', '/app');
    assert.equal(new URL(page.url()).pathname, '/app', 'Authenticated browser should land on the dashboard');
    assert.equal(await drawer(page).getByRole('link', { name: 'Home', exact: true }).count(), 0);
    assert.equal(await drawer(page).getByRole('link', { name: 'Account', exact: true }).count(), 1);
    assert.equal(await page.locator('.mud-appbar a[href="/Account/Manage"]').count(), 0);
    await page.locator('.mud-appbar .shell-username').waitFor();
    await page.locator('footer.site-footer a[href="/privacy"]').waitFor();
    await page.locator('footer.site-footer a[href="/terms"]').waitFor();
    await text(page, '1 of 4 tasks completed').waitFor();
    await text(page, '25%').waitFor();
    await text(page, '1 of 2 milestones completed').waitFor();
    await text(page, 'Projects (2)').waitFor();
    await text(page, 'Assignments (1)').waitFor();
    await page.getByRole('heading', { name: 'Overdue (1)', exact: true }).waitFor();
    await page.getByRole('heading', { name: 'Due today and later (2)' }).waitFor();
    const progress = page.getByRole('progressbar', { name: 'Task progress' });
    assert.equal(await progress.getAttribute('aria-valuenow'), '25');

    const rows = page.getByRole('region', { name: 'Task deadlines' }).getByRole('listitem');
    assert.equal(await rows.count(), 3);
    const expected = [
        ['A Overdue', '2026-12-06', 'Overdue'],
        ['A Today', '2026-12-07', 'Due Today'],
        ['A Soon', '2026-12-10', 'Due Soon']
    ];
    for (const [index, [title, date, urgency]] of expected.entries()) {
        const row = rows.nth(index);
        await text(row, title).waitFor();
        assert.equal(await row.locator('time').getAttribute('datetime'), date);
        assert.match(await row.innerText(), new RegExp(urgency + '$'));
    }
    const projectLink = rows.first().getByRole('link', { name: 'A'.repeat(96) });
    const projectPath = await projectLink.getAttribute('href');
    assert.match(projectPath, /^\/app\/work-items\/[0-9a-f-]{36}$/);
    await projectLink.click();
    await page.waitForURL(url => url.pathname === projectPath);
    const milestone = page.getByRole('checkbox', { name: 'Mark A Open Milestone complete' });
    await milestone.click();
    await page.getByRole('checkbox', { name: 'Mark A Open Milestone incomplete' }).waitFor();

    await dashboard(page);
    await text(page, '2 of 2 milestones completed').waitFor();
    await text(page, '25%').waitFor();
    await rows.first().getByRole('link').click();
    const task = page.locator('[data-task-card]').filter({ hasText: 'A Overdue' });
    await task.locator('.mud-select .mud-input-adornment').click();
    await page.locator('.mud-popover-open .mud-list-item').filter({ hasText: /^Done$/ }).click();
    await page.locator('[data-task-column="Done"]').locator(task).waitFor();

    await dashboard(page);
    await text(page, '2 of 4 tasks completed').waitFor();
    await text(page, '50%').waitFor();
    await text(page, '2 of 2 milestones completed').waitFor();
    await text(page, 'No overdue tasks').waitFor();

    await page.reload();
    await text(page, '2 of 4 tasks completed').waitFor();
    await text(page, '2 of 2 milestones completed').waitFor();

    const b = await page.context().browser().newPage();
    try {
        b.setDefaultTimeout(5000);
        await login(b, 'dashboard-owner-b');
        assert.equal(new URL(b.url()).pathname, '/app');
        await text(b, 'Projects (1)').waitFor();
        await text(b, 'Assignments (0)').waitFor();
        await text(b, '0 of 3 tasks completed').waitFor();
        await text(b, '0 of 1 milestones completed').waitFor();
        const bRows = b.getByRole('region', { name: 'Task deadlines' }).getByRole('listitem');
        await text(bRows.nth(0), 'B Overdue').waitFor();
        await text(bRows.nth(1), 'B Upcoming').waitFor();
        assert.equal(await bRows.count(), 2);
        assert.doesNotMatch(await b.locator('body').innerText(), /A Overdue|A Today|A Soon|A Capstone|A{96}/);
        assert.doesNotMatch(await page.locator('body').innerText(), /B Overdue|B Upcoming|B Undated|B Studio/);
    } finally {
        await b.close();
    }

    await signOut(page);
    const signedOut = await page.goto(new URL('/app', origin).href);
    assert.equal(new URL(page.url()).pathname, '/Account/Login');
    assert.doesNotMatch(await signedOut.text(), /A Overdue|A Today|A Soon|tasks completed|milestones completed/);
    await login(page, 'dashboard-owner-a');
    await text(page, '2 of 4 tasks completed').waitFor();
    await text(page, '2 of 2 milestones completed').waitFor();
    await signOut(page);

    await login(page, 'dashboard-empty');
    await text(page, '0 of 0 tasks completed').waitFor();
    await text(page, '0%').waitFor();
    await text(page, 'Add a task inside a Project to start tracking progress.').waitFor();
    await text(page, 'No overdue tasks').waitFor();
    await text(page, 'No tasks due today or later').waitFor();
}

async function focusWithTab(page, target) {
    for (let step = 0; step < 30; step++) {
        await page.keyboard.press('Tab');
        if (await target.evaluate(el => el === document.activeElement)) return;
    }
    assert.fail('Control must be reachable via Tab');
}

async function assertVisibleFocus(target) {
    assert.equal(await target.evaluate(el => el.matches(':focus-visible')), true);
    assert.notEqual(await target.evaluate(el => getComputedStyle(el).outlineStyle), 'none');
}

async function heldReadStarted(page) {
    const loading = page.getByRole('status').filter({ hasText: 'Loading dashboard…' });
    await loading.waitFor();
    assert.equal(await loading.isVisible(), true);
    assert.equal(await text(page, '1 of 4 tasks completed').count(), 0);
    const input = createInterface({ input: process.stdin });
    try {
        console.log('loading-visible');
        const [message] = await once(input, 'line');
        assert.equal(message, 'read-started');
    } finally {
        input.close();
        process.stdin.pause();
    }
}

async function verifyRecovery(page, phone) {
    await login(page, 'dashboard-owner-a');
    await heldReadStarted(page);

    await text(page, 'Could not load the dashboard. Please try again.').waitFor();
    assert.doesNotMatch(await page.locator('body').innerText(),
        /Synthetic dashboard storage diagnostic|tasks completed|milestones completed|No overdue tasks/);
    const retry = page.getByRole('button', { name: 'Retry', exact: true });
    await focusWithTab(page, retry);
    await assertVisibleFocus(retry);
    await page.keyboard.press('Enter');
    await text(page, '1 of 4 tasks completed').waitFor();
    await text(page, '25%').waitFor();

    const project = page.locator('.dashboard-deadlines').getByRole('link').first();
    await focusWithTab(page, project);
    await assertVisibleFocus(project);
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    if (phone) {
        const lineCount = await project.evaluate(el => {
            const title = document.createRange();
            title.selectNodeContents(el);
            return title.getClientRects().length;
        });
        assert.ok(lineCount > 1, 'The long Project title should wrap on a phone.');
    }
    const cards = await Promise.all(['Work Items', 'Task progress', 'Milestones'].map(name =>
        page.getByRole('heading', { name, exact: true }).boundingBox()));
    assert.equal(phone ? cards[0].y < cards[1].y && cards[1].y < cards[2].y
        : cards.every(card => card.y === cards[0].y), true);
    const projectPath = await project.getAttribute('href');
    await page.keyboard.press('Enter');
    await page.waitForURL(url => url.pathname === projectPath);
    await page.getByRole('heading', { name: 'A'.repeat(96), exact: true }).waitFor();

    if (phone) {
        const toggle = page.getByRole('button', { name: 'Toggle navigation menu' });
        await focusWithTab(page, toggle);
        await page.keyboard.press('Enter');
        await page.locator('.mud-drawer--open').waitFor();
    }
    const link = drawer(page).getByRole('link', { name: 'Dashboard', exact: true });
    await drawer(page).locator('a[href="/app"]:not(.active)').waitFor();
    await focusWithTab(page, link);
    await page.keyboard.press('Enter');
    await page.getByRole('heading', { name: 'Dashboard', level: 1 }).waitFor();
    await text(page, '1 of 4 tasks completed').waitFor();
}

async function verifyCancellation(page) {
    await login(page, 'dashboard-owner-a');
    await heldReadStarted(page);
    await drawer(page).getByRole('link', { name: 'Work Items', exact: true }).click();
    await page.getByRole('heading', { name: 'Work Items', level: 1 }).waitFor();
    assert.equal(await text(page, '1 of 4 tasks completed').count(), 0);
    await dashboard(page);
    await text(page, '1 of 4 tasks completed').waitFor();
}

async function verifyCalendar(page, timed = false) {
    const circuit = page.waitForEvent('websocket', socket => socket.url().includes('/_blazor'));
    await login(page, 'dashboard-owner-a', '/app/work-items');
    await circuit;
    await page.waitForLoadState('networkidle');
    await page.getByRole('link', { name: 'A Capstone', exact: true }).waitFor();

    async function create(open, titleLabel, title, submit, time) {
        console.error('Calendar probe:', title);
        await page.getByRole('button', { name: open, exact: true }).first().click();
        const dialog = page.locator('.mud-dialog:visible');
        try {
            await dialog.waitFor();
            console.error('Dialog contents:', await dialog.innerText());
            const titleInput = dialog.locator('.mud-dialog-content input:not([type=hidden])').first();
            await titleInput.waitFor();
            console.error('Title input for', titleLabel, ':', await titleInput.evaluate(el => el.outerHTML));
            await titleInput.fill(title);
        } catch (error) {
            console.error('Visible dialog count:', await dialog.count());
            console.error('Page text:', await page.locator('body').innerText());
            throw error;
        }
        const picker = dialog.locator('.mud-picker').filter({ has: page.locator('input') });
        await picker.locator('.mud-input-adornment').click();
        const calendar = page.locator('.mud-picker-calendar:visible');
        await calendar.waitFor();
        console.error('Calendar contents:', await calendar.innerText());
        const day = calendar.locator('button.mud-picker-calendar-day:not(.mud-adjacent-month):not(.mud-hidden):visible').filter({ hasText: /^\s*7\s*$/ });
        console.error('Matching day buttons:', await day.count());
        if (await day.count() === 1) console.error('Day markup:', await day.evaluate(el => el.outerHTML));
        await day.click();
        const input = picker.locator('input');
        await input.waitFor();
        // Blazor Server processes the click asynchronously over its circuit.
        const expectedDate = '2026-12-07';
        const deadline = Date.now() + 5000;
        let actualDate = await input.inputValue();
        while (actualDate !== expectedDate && Date.now() < deadline) {
            await new Promise(resolve => setTimeout(resolve, 100));
            actualDate = await input.inputValue();
        }
        console.error('Date after click:', JSON.stringify(actualDate));
        assert.equal(actualDate, expectedDate, 'Calendar must select the fixture Manila date');
        if (timed) {
            const field = dialog.locator('.deadline-time-field');
            await field.getByRole('checkbox', { name: 'Set a deadline time' }).check();
            const hour = field.getByLabel('Hour', { exact: true });
            const minute = field.getByLabel('Minute', { exact: true });
            const period = field.getByLabel('AM/PM', { exact: true });
            await hour.selectOption(String(time[0]));
            await minute.selectOption(String(time[1]));
            await period.selectOption(time[2]);
        }
        await dialog.getByRole('button', { name: submit, exact: true }).click();
        await dialog.waitFor({ state: 'hidden' });
    }

    await create('New Work Item', 'Title', 'Calendar probe project', 'Create', [5, 30, 'PM']);
    await page.getByRole('link', { name: 'Calendar probe project', exact: true }).click();
    await page.waitForLoadState('networkidle');
    await create('Create Task', 'Task Title', 'Calendar probe task', 'Create Task', [12, 5, 'AM']);
    await create('Add Milestone', 'Milestone Title', 'Calendar probe milestone', 'Add Milestone', [12, 0, 'PM']);
}

// Use the same isolated fixture for a responsive layout smoke test and optional screenshots.
async function verifyResponsive(page) {
    const widths = [320, 390, 768, 1280];
    const screenshotDir = process.env.BITSPRINT_UI_SCREENSHOT_DIR;
    const fs = require('node:fs/promises');
    const path = require('node:path');
    if (screenshotDir) await fs.mkdir(screenshotDir, { recursive: true });

    async function inspect(name, locator) {
        await locator.waitFor();
        for (const width of widths) {
            await page.setViewportSize({ width, height: 900 });
            await page.evaluate(async () => {
                await document.fonts.ready;
                await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
            });
            // Allow the responsive drawer's CSS transition to settle.
            await page.waitForTimeout(350);
            const dimensions = await page.evaluate(() => ({
                viewport: document.documentElement.clientWidth,
                root: document.documentElement.scrollWidth,
                body: document.body.scrollWidth,
            }));
            assert.ok(Math.max(dimensions.root, dimensions.body) <= dimensions.viewport + 1,
                `${name} at ${width}px has horizontal overflow: ${JSON.stringify(dimensions)}`);
            if (name === 'account') {
                assert.equal(await page.locator('.navbar-toggler').isVisible(), width < 960,
                    `Account menu breakpoint at ${width}px`);
            }
            if (name === 'work-items') {
                const title = page.getByRole('link', { name: 'A'.repeat(96), exact: true });
                const fits = await title.evaluate(el => {
                    const parent = el.closest('.work-item-card-heading');
                    const chip = parent.querySelector('.mud-chip');
                    return el.scrollWidth <= el.clientWidth + 1 &&
                        el.getBoundingClientRect().right <= chip.getBoundingClientRect().left + 1;
                });
                assert.ok(fits, `Long title overlaps its type chip at ${width}px`);
            }
            if (screenshotDir) await page.screenshot({ path: path.join(screenshotDir, `${name}-${width}.png`), fullPage: true, animations: 'disabled' });
            console.error(`Responsive check: ${name} at ${width}px PASS`);
        }
    }

    await page.goto(new URL('/Account/Login', origin).href);
    await inspect('login', page.locator('.auth-form-card'));
    await page.goto(new URL('/Account/Register', origin).href);
    await inspect('register', page.locator('.auth-form-card'));
    await login(page, 'dashboard-owner-a', '/app');
    await inspect('dashboard', text(page, '1 of 4 tasks completed'));
    await page.goto(new URL('/app/work-items', origin).href);
    const longTitle = page.getByRole('link', { name: 'A'.repeat(96), exact: true });
    await inspect('work-items', longTitle);
    const detailUrl = await longTitle.getAttribute('href');
    await page.goto(new URL(detailUrl, origin).href);
    await inspect('project', page.getByRole('heading', { name: 'A'.repeat(96), exact: true }));
    await page.goto(new URL('/Account/Manage', origin).href);
    await inspect('account', page.getByRole('heading', { name: 'Profile', exact: true }));
}

async function run() {
    const browser = await chromium.launch();
    try {
        const phone = scenario === 'recover-phone';
        const page = await browser.newPage({ viewport: phone ? { width: 375, height: 812 } : { width: 1280, height: 900 } });
        page.setDefaultTimeout(5000);
        if (scenario === 'missing-claim') {
            await page.setExtraHTTPHeaders({ 'X-Test-UserName': 'same-display-name' });
            await page.goto(new URL('/app', origin).href);
            await text(page, 'Sign in to access your workspace.').waitFor();
            assert.doesNotMatch(await page.locator('body').innerText(), /tasks completed|milestones completed/);
        } else if (scenario === 'recover' || phone) {
            await verifyRecovery(page, phone);
        } else if (scenario === 'responsive') {
            await verifyResponsive(page);
        } else if (scenario === 'calendar' || scenario === 'deadline-times') {
            await verifyCalendar(page, scenario === 'deadline-times');
        } else if (scenario === 'cancel') {
            await verifyCancellation(page);
        } else {
            assert.equal(scenario, 'summary');
            await verifySummary(page);
        }
    } finally {
        await browser.close();
    }
}

run().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
