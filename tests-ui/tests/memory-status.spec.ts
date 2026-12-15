// Memory diagnostics chip: a short chip in the top bar, left of the scene name, that opens
// into a details panel on hover (docs/MemoryStatus.md).
//
// Like the busy indicator it is fed by a lock-free route (/memory) and drawn by client-side
// JavaScript (resources/utilities.js); the panel opens on CSS :hover. So this spec checks:
//   1. /memory answers with sane numbers, and keeps answering while a cold KdTree load
//      blocks the update thread - and the panel opens and counts that load meanwhile;
//   2. the top bar holds up in every state: no scene, a short and a very long scene file
//      name, at 1920/1280/1024/800 px. The main row never overflows, the chip stays fully
//      visible, a long name is cut with an ellipsis (tooltip: the whole path), and the
//      panel stays inside the window and above the docked panels;
//   3. -nomemory (every other spec) leaves no chip, and the scene name keeps the right edge.
// The cold load is the ArcBall switch, which picks the centre ray against every active
// surface synchronously (the same stall busy-indicator.spec.ts uses).
//
// Screenshots of every state go to artifacts/memory-status/.
import { test, expect, Page, Browser } from "@playwright/test";
import * as http from "http";
import * as fs from "fs";
import * as path from "path";
import { launchPro3d, Pro3d, surfaceShadersReady, derivedScene, MEMORY_READOUT } from "../src/pro3d";

const artifacts = path.join(__dirname, "..", "artifacts", "memory-status");

// a cold shader cache keeps the surface out of the view for minutes; the gates below wait
test.setTimeout(15 * 60_000);

const LONG_NAME =
    "a_very_long_scene_file_name_that_keeps_going_to_test_how_the_top_bar_handles_it_without_breaking_layout";
const WIDTHS = [1920, 1280, 1024, 800];

type Memory = {
    kdtree: { loaded: number; loading: number; bytes: number; budget: number };
    heap: number;
    process: number;
};
type Sample = Memory & { rtt: number };

/** One GET /memory, with its round-trip time; rejects on transport failure. */
function getMemory(url: string): Promise<Sample> {
    const started = Date.now();
    return new Promise((resolve, reject) => {
        const req = http.get(`${url}memory`, (res) => {
            let body = "";
            res.setEncoding("utf-8");
            res.on("data", (c) => (body += c));
            res.on("end", () => {
                try {
                    resolve({ ...JSON.parse(body), rtt: Date.now() - started });
                } catch (e) {
                    reject(new Error(`/memory returned ${res.statusCode}: ${body}`));
                }
            });
        });
        req.on("error", reject);
        req.setTimeout(10_000, () => req.destroy(new Error("/memory timed out after 10s")));
    });
}

/** The test scene, generated under `name`.pro3d so the top bar shows that file name. Built
 *  from the template on its own, so a test can run alone (`-g`) in a clean checkout. */
function sceneNamed(name: string): string {
    return derivedScene(name, () => {}, artifacts);
}

/** The chip as the browser sees it; `null` when it is not in the page. */
async function chip(page: Page) {
    return page.evaluate(() => {
        const el = document.querySelector(".pro3d-topbar .pro3d-memory") as HTMLElement | null;
        if (!el) return null;
        const details = el.querySelector(".pro3d-memory-details") as HTMLElement;
        const r = el.getBoundingClientRect();
        const d = details.getBoundingClientRect();
        const rows = Array.from(details.querySelectorAll("tr")).map((tr) =>
            Array.from(tr.querySelectorAll("td")).map((td) => td.textContent ?? ""));
        return {
            short: el.querySelector(".pro3d-memory-short")?.textContent ?? "",
            over: el.classList.contains("over"),
            left: r.left, right: r.right, top: r.top, bottom: r.bottom,
            details: {
                display: getComputedStyle(details).display,
                left: d.left, right: d.right, top: d.top, bottom: d.bottom,
                rows,
            },
        };
    });
}

/** The main row's geometry: does it overflow, where is the scene name, is it cut. */
async function mainRow(page: Page) {
    return page.evaluate(() => {
        const row = document.querySelector(".pro3d-topbar .ui.menu") as HTMLElement;
        const item = row.querySelector(".pro3d-scene-item") as HTMLElement;
        const text = row.querySelector(".pro3d-scene-name-text") as HTMLElement;
        const r = row.getBoundingClientRect();
        const s = item.getBoundingClientRect();
        return {
            vw: window.innerWidth,
            rowClient: row.clientWidth,
            rowScroll: row.scrollWidth,
            rowHeight: Math.round(r.height),
            docScroll: document.documentElement.scrollWidth,
            sceneLeft: s.left, sceneRight: s.right,
            text: text?.textContent ?? "",
            title: text?.getAttribute("title") ?? "",
            textCut: !!text && text.scrollWidth > text.clientWidth + 1,
            textVisibleWidth: text ? text.clientWidth : 0,
        };
    });
}

/** Opens the panel by hovering the chip (a real mouse move: :hover is what opens it). */
async function hoverChip(page: Page) {
    await page.locator(".pro3d-topbar .pro3d-memory").hover();
    await expect.poll(async () => (await chip(page))?.details.display, { timeout: 5_000 }).toBe("block");
}

/** The panel is on top: the element at its centre belongs to it (not a docked panel). */
async function panelOnTop(page: Page) {
    return page.evaluate(() => {
        const d = document.querySelector(".pro3d-memory-details") as HTMLElement;
        const r = d.getBoundingClientRect();
        const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
        return !!hit && d.contains(hit);
    });
}

async function openMain(browser: Browser, app: Pro3d, width: number) {
    const page = await browser.newPage({ viewport: { width, height: 800 } });
    await page.goto(app.url);
    await page.waitForSelector(".pro3d-topbar .ui.menu", { timeout: 120_000 });
    return page;
}

/** Checks the top bar of one launch at every width, saving screenshots `label-<w>`. */
async function checkLayout(browser: Browser, app: Pro3d, label: string, expectChip: boolean, longName: boolean) {
    const page = await openMain(browser, app, WIDTHS[0]);
    if (expectChip)
        await expect.poll(async () => (await chip(page))?.short ?? "", { timeout: 15_000 }).toMatch(/^\d+\.\d GB$/);
    else
        await page.waitForTimeout(3000);

    for (const w of WIDTHS) {
        await page.setViewportSize({ width: w, height: 800 });
        await page.waitForTimeout(400);
        const row = await mainRow(page);
        const c = await chip(page);
        console.log(`[topbar] ${label} w=${w} row=${JSON.stringify(row)} chip=${c ? `${c.short} ${Math.round(c.left)}-${Math.round(c.right)}` : "none"}`);
        await page.locator(".pro3d-topbar").screenshot({ path: path.join(artifacts, `${label}-${w}.png`) });

        // the main row never overflows and never wraps into a second line
        expect(row.rowScroll, `${label} @${w}: the main row overflows`).toBeLessThanOrEqual(row.rowClient + 1);
        expect(row.rowHeight, `${label} @${w}: the main row wrapped`).toBeLessThanOrEqual(40);
        // the scene name keeps the right edge, inside the window
        expect(row.sceneRight, `${label} @${w}: scene name not at the right edge`).toBeGreaterThan(row.vw - 2);
        expect(row.sceneRight, `${label} @${w}: scene name outside the window`).toBeLessThanOrEqual(row.vw + 1);

        if (longName) {
            expect(row.title, `${label}: the tooltip is not the whole path`).toContain(LONG_NAME);
            // at full HD the long name may fit; below it, it must be cut, not pushed out
            if (w <= 1280) expect(row.textCut, `${label} @${w}: long name not cut with an ellipsis`).toBe(true);
        }

        if (expectChip) {
            expect(c, `${label} @${w}: chip missing`).not.toBeNull();
            expect(c!.left, `${label} @${w}: chip off the left`).toBeGreaterThanOrEqual(0);
            expect(c!.right, `${label} @${w}: chip off the right`).toBeLessThanOrEqual(row.vw);
            expect(c!.right, `${label} @${w}: chip not left of the scene name`).toBeLessThanOrEqual(row.sceneLeft + 1);
            expect(c!.details.display, `${label} @${w}: panel open without hover`).toBe("none");

            await hoverChip(page);
            const h = (await chip(page))!;
            expect(h.details.left, `${label} @${w}: panel off the left`).toBeGreaterThanOrEqual(0);
            expect(h.details.right, `${label} @${w}: panel off the right`).toBeLessThanOrEqual(row.vw + 1);
            expect(h.details.top, `${label} @${w}: panel not below the chip`).toBeGreaterThanOrEqual(h.bottom - 1);
            expect(await panelOnTop(page), `${label} @${w}: panel covered by the docked panels`).toBe(true);
            await page.screenshot({
                path: path.join(artifacts, `${label}-${w}-hover.png`),
                clip: { x: Math.max(0, h.details.left - 200), y: 0, width: Math.min(w, h.details.right - h.details.left + 220), height: h.details.bottom + 10 },
            });
            await page.mouse.move(5, 300);
            await expect.poll(async () => (await chip(page))!.details.display, { timeout: 5_000 }).toBe("none");
        } else {
            expect(c, `${label}: chip present with -nomemory`).toBeNull();
        }
    }
    await page.close();
}

test.describe("with the test scene", () => {
    let app: Pro3d;
    test.beforeAll(async () => {
        fs.mkdirSync(artifacts, { recursive: true });
        app = await launchPro3d(undefined, undefined, [MEMORY_READOUT]);
    });
    test.afterAll(async () => { await app?.stop(); });

    test("/memory answers with sane numbers and the chip's panel shows them", async ({ browser }) => {
        const m = await getMemory(app.url);
        expect(m.kdtree.budget, "KdTree budget").toBeGreaterThan(0);
        expect(m.kdtree.loaded, "loaded KdTrees").toBeGreaterThanOrEqual(0);
        expect(m.kdtree.bytes, "KdTree bytes").toBeGreaterThanOrEqual(0);
        expect(m.heap, "managed heap").toBeGreaterThan(0);
        expect(m.process, "process working set").toBeGreaterThan(0);

        const page = await openMain(browser, app, 1600);
        await expect.poll(async () => (await chip(page))?.short ?? "", { timeout: 15_000 }).toMatch(/^\d+\.\d GB$/);
        await hoverChip(page);
        const rows = (await chip(page))!.details.rows;
        const labels = rows.map((r) => r[0]);
        expect(labels).toEqual(["Process (working set)", "Managed heap", "Picking", "KdTrees loaded", "KdTree memory"]);
        expect(rows[4][1], "KdTree memory row").toMatch(/^\d+ \/ \d+ MB {2}\(\d+%\)$/);
        await page.close();
    });

    test("a cold KdTree load is counted while it blocks, and the panel opens during the load", async ({ browser }) => {
        const main = await openMain(browser, app, 1600);
        await expect.poll(async () => (await chip(main))?.short ?? "", { timeout: 15_000 }).toMatch(/GB$/);

        const render = await browser.newPage();
        await render.goto(`${app.url}?page=render`);
        await render.waitForSelector("img.rendercontrol", { timeout: 120_000 });
        await surfaceShadersReady(render);
        await render.waitForSelector("div.pro3d-tool", { timeout: 120_000 });
        await render.waitForTimeout(20_000); // let the OPC patches stream in

        const before = await getMemory(app.url);

        // poll /memory throughout the stall: it must keep answering promptly. A failed poll is
        // recorded, not thrown - a rejection here would escape as an unhandled one before
        // `await loop` and leave the loop running.
        const samples: Sample[] = [];
        const failures: string[] = [];
        let running = true;
        const loop = (async () => {
            while (running) {
                try { samples.push(await getMemory(app.url)); }
                catch (e) { failures.push(String(e)); }
                await new Promise((res) => setTimeout(res, 50));
            }
        })();
        const loadingNow = () => samples.length > 0 && samples[samples.length - 1].kdtree.loading > 0;

        // ArcBall: picks the centre ray against every active surface, synchronously, on the
        // update thread, loading the KdTrees under it cold
        await render.evaluate(() => {
            const buttons = Array.from(document.querySelectorAll("div.pro3d-tool"));
            const t = buttons.find((b) => {
                const i = b.querySelector("i");
                return !!i && ["dot", "circle", "outline", "icon"].every((c) => i.classList.contains(c));
            });
            (t as HTMLElement | undefined)?.click();
        });
        // The click only queues the ArcBall message, so wait until /memory reports the load in
        // progress, then hover: the panel must open while it runs (CSS :hover needs no
        // server), which the sample taken after the hover confirms.
        await expect.poll(() => loadingNow(), { timeout: 15_000, intervals: [20] }).toBe(true);
        await main.bringToFront();
        await hoverChip(main);
        const n = samples.length;
        await expect.poll(() => samples.length, { timeout: 5_000, intervals: [20] }).toBeGreaterThan(n);
        const stillLoadingAfterHover = samples[n].kdtree.loading > 0;
        await render.waitForTimeout(8_000);
        running = false;
        await loop;

        const after = await getMemory(app.url);
        const slowest = samples.reduce((a, s) => (s.rtt > a ? s.rtt : a), 0);
        console.log(`[memory] before=${JSON.stringify(before.kdtree)} after=${JSON.stringify(after.kdtree)} ` +
            `polls=${samples.length} failures=${failures.length} slowest=${slowest}ms ` +
            `stillLoadingAfterHover=${stillLoadingAfterHover}`);

        expect(failures, "/memory failed during the load").toEqual([]);
        expect(stillLoadingAfterHover, "the load ended before the panel was open - the hover did not happen during it")
            .toBe(true);
        expect(after.kdtree.loaded, "no KdTree was loaded by the ArcBall pick - the spec exercises nothing")
            .toBeGreaterThan(before.kdtree.loaded);
        expect(after.kdtree.bytes, "loaded KdTrees but no bytes counted").toBeGreaterThan(before.kdtree.bytes);
        expect(samples.length, "/memory stopped answering during the load").toBeGreaterThan(20);
        // The maximum, not a percentile: requests are sequential, so a route behind app.lock
        // would show up as ONE slow sample spanning the whole load (~1 s on this data), not
        // as many. 1500 ms leaves room for a GC pause while the triangle arrays are allocated.
        expect(slowest, "/memory blocked behind the update thread").toBeLessThan(1500);

        // the open panel catches up within a couple of polls
        await expect.poll(async () => {
            const rows = (await chip(main))!.details.rows;
            const loaded = rows.find((r) => r[0] === "KdTrees loaded");
            return loaded ? Number(loaded[1].split(" ")[0]) : -1;
        }, { timeout: 15_000 }).toBe(after.kdtree.loaded);
        await main.screenshot({ path: path.join(artifacts, "after-cold-load-hover.png"), clip: { x: 1000, y: 0, width: 600, height: 220 } });

        await main.close();
        await render.close();
    });

    test("top bar layout with the test scene's (short) name", async ({ browser }) => {
        await checkLayout(browser, app, "short", true, false);
    });
});

test("over the KdTree budget the chip's number turns amber, not just its icon", async ({ browser }) => {
    // a 1 MB budget: the first cold load is over it (the tree just loaded is always kept)
    const app = await launchPro3d(undefined, { PRO3D_KDTREE_BUDGET_MB: "1" }, [MEMORY_READOUT]);
    try {
        const main = await openMain(browser, app, 1600);
        const render = await browser.newPage();
        await render.goto(`${app.url}?page=render`);
        await render.waitForSelector("img.rendercontrol", { timeout: 120_000 });
        await surfaceShadersReady(render);
        await render.waitForSelector("div.pro3d-tool", { timeout: 120_000 });
        await render.waitForTimeout(20_000);
        await render.evaluate(() => {
            const t = Array.from(document.querySelectorAll("div.pro3d-tool")).find((b) => {
                const i = b.querySelector("i");
                return !!i && ["dot", "circle", "outline", "icon"].every((c) => i.classList.contains(c));
            });
            (t as HTMLElement | undefined)?.click();
        });
        await expect.poll(async () => (await getMemory(app.url)).kdtree.loaded, { timeout: 60_000 }).toBeGreaterThan(0);
        await expect.poll(async () => (await chip(main))?.over, { timeout: 15_000 }).toBe(true);

        // amber is #e3b341 = rgb(227, 179, 65); the bar-wide `.item > span` rule used to keep
        // the number bright white
        const color = await main.evaluate(() =>
            getComputedStyle(document.querySelector(".pro3d-memory .pro3d-memory-short")!).color);
        expect(color, "the chip's number is not amber over the budget").toBe("rgb(227, 179, 65)");
        await main.locator(".pro3d-topbar .pro3d-memory").screenshot({ path: path.join(artifacts, "over-budget-chip.png") });
        await main.close();
        await render.close();
    } finally {
        await app.stop();
    }
});

test("top bar layout with a very long scene file name", async ({ browser }) => {
    const app = await launchPro3d(sceneNamed(LONG_NAME), undefined, [MEMORY_READOUT]);
    try { await checkLayout(browser, app, "long", true, true); } finally { await app.stop(); }
});

test("top bar layout without a scene (*new scene)", async ({ browser }) => {
    const app = await launchPro3d("", undefined, [MEMORY_READOUT]);
    try { await checkLayout(browser, app, "new-scene", true, false); } finally { await app.stop(); }
});

test("-nomemory (the default for every other spec): no chip, the scene name keeps the right edge", async ({ browser }) => {
    const app = await launchPro3d(sceneNamed(LONG_NAME));
    try {
        await checkLayout(browser, app, "nomemory-long", false, true);
        // the route stays mounted either way - the flag is about the UI
        expect((await getMemory(app.url)).kdtree.budget).toBeGreaterThan(0);
    } finally {
        await app.stop();
    }
});
