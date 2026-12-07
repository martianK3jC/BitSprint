const assert = require('node:assert/strict');
const { chromium } = require(process.env.BITSPRINT_OFFLINE_PLAYWRIGHT_MODULE);

async function verifyStatusRecovery() {
    const [url, owner, taskId] = process.argv.slice(2);
    const browser = await chromium.launch();
    try {
        const page = await browser.newPage({ extraHTTPHeaders: { 'X-Test-UserId': owner } });
        page.setDefaultTimeout(5000);
        const circuit = page.waitForEvent('websocket', socket => socket.url().includes('/_blazor'));
        await page.goto(url);
        await circuit;
        await page.waitForLoadState('networkidle');

        const card = page.locator(`[data-task-card="${taskId}"]`);
        const status = card.locator('.mud-select.mud-input-control');
        async function selectDone() {
            await status.locator('.mud-input-adornment').click();
            await page.locator('.mud-popover-open .mud-list-item').filter({ hasText: /^Done$/ }).click();
        }

        await selectDone();
        await page.getByText('Could not reach the database', { exact: false }).waitFor();
        assert.equal(await card.locator('xpath=ancestor::*[@data-task-column]').getAttribute('data-task-column'), 'ToDo');
        assert.match(await status.innerText(), /\bTo Do\b/, 'A failed move must restore the persisted selection');

        await selectDone();
        await page.locator('[data-task-column="Done"]').locator(card).waitFor();
        await page.getByText('1 of 1 tasks completed', { exact: false }).waitFor();
    } finally {
        await browser.close();
    }
}

verifyStatusRecovery().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
