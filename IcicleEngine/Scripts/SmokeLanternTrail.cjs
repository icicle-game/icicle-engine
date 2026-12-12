// Run with Playwright installed for the test runner. Pass a locally served Lantern Trail URL.
const { chromium } = require('playwright')
const { mkdirSync, writeFileSync } = require('node:fs')
const { join } = require('node:path')
const assert = require('node:assert/strict')

const [url, output = 'TrailChecks'] = process.argv.slice(2)
if (!url || !['localhost', '127.0.0.1', '[::1]'].includes(new URL(url).hostname))
    throw new Error('Pass a local Preview URL and optionally an output directory.')
mkdirSync(output, { recursive: true })

async function run() {
    const browser = await chromium.launch({
        headless: process.env.ICICLE_HEADED !== '1',
        args: ['--enable-unsafe-webgpu', '--enable-features=Vulkan', '--use-angle=vulkan',
            '--use-vulkan=swiftshader', '--disable-vulkan-surface'],
    })
    const page = await browser.newPage({ viewport: { width: 960, height: 540 }, hasTouch: true })
    const errors = []
    const ranges = []
    page.on('pageerror', error => errors.push(error.message))
    page.on('console', msg => { if (msg.type() === 'error') errors.push(msg.text()) })
    page.on('response', res => { if (res.url().endsWith('.icpak')) ranges.push(res.status()) })
    page.setDefaultTimeout(12000)

    // Read what the browser presented. A successfully submitted GPU command can still yield a blank canvas.
    async function expectFrame(name, kind, col = 0, row = 2) {
        const end = Date.now() + 12000
        do {
            const png = await page.screenshot()
            const ok = await page.evaluate(async ({ bytes, kind, col, row }) => {
                const bitmap = await createImageBitmap(new Blob([Uint8Array.from(atob(bytes), c => c.charCodeAt(0))]))
                const { width: w, height: h } = bitmap
                const ctx = new OffscreenCanvas(w, h).getContext('2d')
                ctx.drawImage(bitmap, 0, 0)
                bitmap.close()
                const data = ctx.getImageData(0, 0, w, h).data
                function near(x, y, r, g, b) {
                    const i = 4 * (Math.floor(y) * w + Math.floor(x))
                    return Math.abs(data[i] - r) + Math.abs(data[i + 1] - g) + Math.abs(data[i + 2] - b) < 14
                }
                if (kind === 'settings') return near(250, 255, 255, 204, 82)
                if (kind === 'localized') {
                    if (!near(250, 280, 255, 204, 82)) return false
                    let strokes = 0
                    for (let y = 180; y < 253; y++) for (let x = 225; x < 447; x++)
                        if (near(x, y, 255, 250, 214)) strokes++
                    return strokes > 800 && !near(200, 209, 255, 250, 214)
                }
                if (kind === 'menu') return near(10, 5, 45, 89, 118) && near(250, 280, 255, 204, 82)
                if (kind === 'paused') return near(250, 230, 255, 204, 82)
                if (kind === 'won') return near(10, 5, 21, 40, 64) && near(250, 308, 255, 204, 82)
                const tile = Math.floor(Math.min((w - 18) / 9, (h - 84) / 5))
                const x = (w - tile * 9) / 2 + (col + .5) * tile
                const y = (h - tile * 5 + 36) / 2 + (row + .50) * tile
                for (let i = 0; i < 5; i++)
                    if (near(x, y + i, 239, 82, 68) && near(x - tile * .2, y + i, 239, 82, 68)) return true
                return false
            }, { bytes: png.toString('base64'), kind, col, row })
            const errorCode = await page.evaluate(() => document.querySelector('#diagnostic')?.textContent)
            if (errorCode) throw new Error('Driver failure ' + errorCode)
            if (ok) {
                if (name) writeFileSync(join(output, name + '.png'), png)
                return
            }
        } while (Date.now() < end)
        throw new Error('Missing ' + kind + ' at (' + col + ', ' + row + ') ' + name)
    }

    const checkpoint = async level => page.waitForFunction(target => {
        const key = Object.keys(localStorage).find(k => k.endsWith('/saves/trail:path'))
        return key && JSON.parse(localStorage[key]).data.level === target
    }, level)

    async function walk(route) {
        let x = 0, y = 2
        for (const direction of route) {
            const [key, dx, dy] = { R: ['Right', 1, 0], L: ['Left', -1, 0], D: ['Down', 0, 1], U: ['Up', 0, -1] }[direction]
            await page.keyboard.press('Arrow' + key)
            x += dx
            y += dy
            if (x !== 8 || y !== 2) await expectFrame('', 'keeper', x, y)
        }
    }

    try {
        await page.goto(url)
        await expectFrame('Menu', 'menu')
        await page.keyboard.press('o')
        await expectFrame('Controls', 'settings')
        await page.keyboard.press('t')
        await page.waitForFunction(() => {
            const key = Object.keys(localStorage).find(k => k.endsWith('/settings/game:language'))
            return key && JSON.parse(localStorage[key]).data === 'zh-CN'
        })
        await page.reload()
        await expectFrame('Chinese', 'localized')
        await page.mouse.click(330, 285)
        await checkpoint(1)
        await expectFrame('Cove', 'keeper')
        await page.evaluate(async () => {
            const bridge = await import('/icicle-browser.js')
            const id = bridge.audioCreate()
            const wait = async state => {
                const limit = performance.now() + 3000
                while (bridge.audioGetState(id) !== state) {
                    if (performance.now() > limit) throw new Error('Expected Web Audio state ' + state)
                    await new Promise(resolve => requestAnimationFrame(resolve))
                }
            }
            try {
                bridge.audioResume(id)
                await wait('running')
                window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }))
                window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }))
                await wait('suspended')
                bridge.audioResume(id)
                await new Promise(resolve => requestAnimationFrame(resolve))
                window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))
                await new Promise(resolve => requestAnimationFrame(resolve))
                if (bridge.audioGetState(id) !== 'suspended') throw new Error('Unexpected autoplay on return')
                bridge.audioResume(id)
                await wait('running')
            } finally {
                bridge.audioDispose(id)
            }
        })
        await expectFrame('Background', 'paused')
        await page.keyboard.press('Escape')
        await expectFrame('Foreground', 'keeper')
        await walk('UURRRRRDRDDDLLLRRRURRU')
        await checkpoint(2)
        await expectFrame('Summit', 'keeper')
        await page.reload()
        await expectFrame('Continue', 'menu')
        await page.keyboard.press('Enter')
        await expectFrame('Resumed', 'keeper')
        await walk('DRRDUUURRURRRRDD')
        await expectFrame('Won', 'won')
        await page.keyboard.press('Enter')
        await checkpoint(1)
        await expectFrame('Returned', 'menu')
        await page.setViewportSize({ width: 390, height: 844 })
        await page.keyboard.press('Enter')
        await expectFrame('Portrait', 'keeper')
        for (let i = 0; i < Number(process.env.ICICLE_RESIZE_CYCLES ?? 1); i++) {
            await page.setViewportSize({ width: 960, height: 540 })
            await expectFrame('', 'keeper')
            await page.setViewportSize({ width: 390, height: 844 })
            await expectFrame('', 'keeper')
        }
        await page.touchscreen.tap(31, 399)
        await expectFrame('Tap', 'keeper', 0, 1)
        assert.ok(ranges.length >= 2 && ranges.every(code => code === 206))
        assert.deepEqual(errors, [])
        console.log('Passed Chinese setting, both levels, reload, pause, resume, portrait and touch with', ranges.length, 'partial responses.')
    } catch (error) {
        await page.screenshot({ path: join(output, 'Failure.png') })
        console.error(errors.slice(0, 4), ranges)
        throw error
    } finally {
        await browser.close()
    }
}

run().catch(error => { console.error(error); process.exitCode = 1 })
