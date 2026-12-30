"""Measure the real residual dialog via a local Vite server and isolated Edge context."""
import argparse
import json
from urllib.parse import urlparse
from playwright.sync_api import expect, sync_playwright

parser = argparse.ArgumentParser()
parser.add_argument("url")
args = parser.parse_args()
assert urlparse(args.url).hostname in ("127.0.0.1", "localhost")
with sync_playwright() as playwright:
    browser = playwright.chromium.launch(channel="msedge", headless=True)
    for count in (1000, 5000, 20000):
        page = browser.new_page()
        def expose_dialog(route):
            response = route.fetch()
            route.fulfill(response=response, body=response.text() + "\nexport {ResidualDialog, words};")
        page.route("**/src/App.tsx", expose_dialog)
        page.goto(args.url)
        page.wait_for_load_state("networkidle")
        cdp = page.context.new_cdp_session(page)
        cdp.send("HeapProfiler.collectGarbage")
        heap = cdp.send("Runtime.getHeapUsage")["usedSize"]
        mount_ms = page.evaluate("""async count => {
          const {ResidualDialog,words}=await import('/src/App.tsx');
          const React=(await import('/node_modules/.vite/deps/react.js')).default;
          const {createRoot}=(await import('/node_modules/.vite/deps/react-dom_client.js')).default;
          const container=document.body.appendChild(document.createElement('div'));
          const root=createRoot(container);
          const items=Array.from({length:count},(_,index)=>({index,path:'C:/fixture/file'+index,kind:'File',canClean:index!==1,selected:false}));
          const residual={reviewId:'fixture',groups:[{app:{id:'fixture',name:'Fixture'},offset:0,count}],items};
          const run=async(action,args)=>{window.fixtureLastAction=action;if(action==='selectResidual'){items[args.index].selected=args.selected;draw()}return true};
          const draw=()=>root.render(React.createElement(ResidualDialog,{residual:{...residual},lang:words.en,run}));
          const start=performance.now();draw();
          await new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)));
          return performance.now()-start;
        }""", count)
        rows = page.locator(".ud-item")
        assert rows.count() == 50, (count, rows.count())
        clean = page.locator(".ud-residual-footer .residual-danger")
        expect(clean).to_be_disabled()
        assert rows.nth(1).locator("input").count() == 0
        toggle = rows.first.locator("input")
        select_ms = page.evaluate("""async()=>{const start=performance.now();document.querySelector('.ud-item input').click();
          await new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r)));return performance.now()-start}""")
        assert toggle.is_checked()
        expect(clean).to_be_enabled()
        clean.click()
        assert page.evaluate("window.fixtureLastAction") == "deleteReviewedResiduals"
        page.get_by_role("button", name="Next", exact=True).click()
        assert rows.first.locator("input").get_attribute("aria-label").endswith("file50")
        page.get_by_role("button", name="Previous", exact=True).click()
        assert rows.first.locator("input").is_checked()
        cdp.send("HeapProfiler.collectGarbage")
        delta = cdp.send("Runtime.getHeapUsage")["usedSize"] - heap
        for selector in (".residual-kind-group > summary", ".residual-group > summary"):
            page.locator(selector).focus()
            page.keyboard.press("Enter")
            expect(rows).to_have_count(0)
            page.keyboard.press("Enter")
            expect(rows).to_have_count(50)
        print(json.dumps(dict(items=count, visible=rows.count(), collapsed=0, mount_ms=round(mount_ms,1),
            selection_ms=round(select_ms,1), heap_delta_bytes=delta)), flush=True)
        page.close()
    browser.close()
