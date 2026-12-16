"""合并页面离线回归。只使用记录消息的测试宿主，不调用驱动或引导。"""
from pathlib import Path
import json
from playwright.sync_api import sync_playwright
base=Path(__file__).resolve().parent
out=base/'.artifacts'
events=json.loads((out/'ui.json').read_text('utf8'))
samples={e['action']: e['payload'] for e in events}
def run(p):
    b=p.chromium.launch(channel='msedge',headless=True)
    page=b.new_page(viewport={'width':1280,'height':800})
    errors=[]
    page.on('pageerror',lambda e: errors.append(str(e)))
    page.set_default_timeout(3000)
    page.add_init_script("""window.sent=[]; window.chrome=window.chrome||{};window.chrome.webview={
    addEventListener(k,fn){window.deliver=x=>fn({data:x});},
    postMessage(m){window.sent.push(m);setTimeout(()=>window.deliver({kind:'res',id:m.id,action:m.action,payload:{ok:true,data:m.action==='unlock.query40'?{result:'未发现 CMP 40HX'}:{}}}),5);}
    };""")
    page.goto((base.parent/'web/index.html').as_uri())
    def evt(action,payload):
        page.evaluate("([action,payload])=>deliver({kind:'evt',action,payload})",[action,payload])
    def nav(x):
        page.click('nav [data-page="'+x+'"]')
    def check(sel):
        return page.locator(sel)
    def capture(name):
        page.wait_for_timeout(300)
        page.screenshot(path=out/(name+'.png'))
    try:
        assert not errors,errors
        for event in events: evt(event['action'],event['payload'])
        gpu=samples['device.snapshot']['gpu']
        s=dict(samples['sensors.tick'],capturedAt=page.evaluate("new Date().toISOString()"))
        evt('device.snapshot',dict(samples['device.snapshot'],sensors=s))
        capture('overview')
        evt('thermal.state',dict(cpu=dict(value=56.25,source='test'),disk=dict(value=32.0,source='test'),capturedAt=s['capturedAt']))
        evt('device.snapshot',dict(samples['device.snapshot'],sensors=s))
        evt('device.snapshot',dict(samples['device.snapshot'],sensors=dict(s,capturedAt='2000-01-01T00:00:00.000Z')))
        assert '已过期' in check('#textGpuTemp').inner_text()
        evt('sensors.tick',dict(s,valid=False,sequence=s['sequence']+1))
        assert '不可用' in check('#textGpuTemp').inner_text()
        evt('sensors.tick',dict(s,temp=43.03,fanPercent=0,valid=True,sequence=s['sequence']+2))
        assert '43.0' in check('#textGpuTemp').inner_text()
        assert check('#cpuTemp').inner_text()=='56.3 °C' and check('#boardTemp').inner_text()=='未提供'
        assert check('#diskTemp').inner_text()=='32.0 °C'
        evt('sensors.tick',dict(s,key="wrong",valid=True,temp=99,sequence=s['sequence']+3))
        assert '43.0' in check('#textGpuTemp').inner_text()
        evt('window.activity',dict(moving=True,minimized=False))
        assert page.evaluate("document.body.classList.contains('window-moving')")
        evt('window.activity',dict(moving=False,minimized=False))
        capture('device')
        if len(samples['gpu.list']['gpus'])>1:
            other=next(x for x in samples['gpu.list']['gpus'] if x['key']!=gpu['key'])
            check('#deviceSelector').select_option(other['key'])
            assert page.evaluate("sent.at(-1).payload.deviceKey")==other['key']
        nav('about')
        page.wait_for_function("Array.from(document.querySelectorAll('#view-about img')).every(i=>i.naturalWidth>0)")
        assert not check('#view-about [data-action="about.refresh"]').count()
        assert check('#view-about img').count()==3
        assert page.evaluate("sent.some(m=>m.action==='about.load')")
        for field in ['authorFace','groupFace4','groupFace5']:
            assert check('#'+field).get_attribute('src')==samples['about.state'][field]
        capture('about')
        for ident in ['group4','group5','github','gitee','gitcode']:
            page.click('[data-key="'+ident+'"]')
            assert page.evaluate("sent.at(-1).payload.key")==ident
        nav('unlock')
        evt('unlock.state',{'firmware90':True,'export40Version':None,'has90':True,'mode':'None','isUefi':True,'channels':[{'id':'A','available':True,'label':'UEFI 直启'},{'id':'B','available':True,'label':'UEFI Shell'}]})
        assert not check('[data-card="50HX"]').count()
        page.click('.seg-btn[data-card="40HX"]')
        assert check('#btnUnlockInstall').is_disabled()
        capture('latch40')
        page.click('[data-card="40HX"][data-op="check"]')
        assert page.evaluate("sent.at(-1).action==='unlock.query40'")
        page.wait_for_function("document.getElementById('query40Result').textContent.includes('未发现 CMP 40HX')")
        assert not check('[data-card="40HX"][data-op="uninstall"]').count()
        page.click('#safetyCover')
        assert check('#btnUnlockInstall').is_disabled()
        assert not page.evaluate("sent.some(m=>m.payload?.op==='install')")
        evt('unlock.state',{'firmware90':True,'export40Version':'2.2.2','has90':True,'mode':'None','isUefi':True,'channels':[{'id':'A','available':True,'label':'UEFI 直启'}]})
        if check('#safetyCover').get_attribute('aria-expanded')!='true': page.click('#safetyCover')
        assert check('#btnUnlockInstall').inner_text().strip()=='导出固件'
        page.click('#btnUnlockInstall')
        page.wait_for_function("sent.some(m=>m.action==='unlock.export40') && document.getElementById('btnUnlockInstall').disabled")
        assert not page.evaluate("sent.some(m=>m.action==='unlock.install')")
        capture('export40')
        page.click('.seg-btn[data-card="90HX"]')
        assert check('#btnUnlockInstall').is_disabled()
        page.click('#safetyCover')
        page.click('#btnUnlockInstall')
        page.click('#modalConfirmBtn')
        assert page.evaluate("sent.at(-1).action=='unlock.install' && sent.at(-1).payload.cardType=='90HX'")
        nav('dlss')
        assert check('#btnDlssRemove').is_visible() and not check('#btnDlssDeploy').count()
        page.click('[data-browse-target="dlssGameDirInput"]')
        assert page.evaluate("sent.at(-1).action==='dialog.browse'")
        nav('update')
        assert '尚未检查' in check('#updateHasUpdateBadge').inner_text()
        assert check('#btnUpdateApply').is_disabled()
        assert check('#cfgUpdateSource option').count()==4
        capture('update')
        u=dict(samples['update.state'],latestVersion='7.0.1',hasUpdate=True,checkedAt='12:00',origin='github',verified=True,signed=False)
        evt('update.state',u)
        assert check('#btnUpdateDownload').is_disabled() and check('#btnUpdateApply').is_disabled()
        evt('update.state',dict(u,signed=True,verified=False))
        assert check('#btnUpdateDownload').is_enabled() and check('#btnUpdateApply').is_disabled()
        evt('settings.state',dict(updateSource='gitee'))
        assert check('#cfgUpdateSource + .hx-select-trigger').inner_text()=='Gitee'
        page.click('#cfgUpdateSource + .hx-select-trigger')
        page.click('.hx-select-menu.is-open [data-hx-index="3"]')
        page.click('#btnUpdateDownload')
        page.wait_for_function("sent.some(msg=>msg.action==='update.download')")
        assert page.evaluate("sent.some(msg=>msg.action==='settings.save' && msg.payload.updateSource==='gitcode')")
        evt('update.state',dict(u,signed=True,verified=True))
        assert check('#btnUpdateApply').is_enabled()
        evt('gpu.list',samples['gpu.list'])
        assert check('#btnUpdateApply').is_enabled()
        evt('app.version',dict(version='7.0.0',preview=True))
        assert check('#btnUpdateApply').is_disabled() and check('#btnUpdateDownload').is_disabled()
        evt('update.state',dict(u,signed=True,verified=False,hasUpdate=False,fromMirror=True))
        assert '镜像' in check('#updateHasUpdateBadge').inner_text()
        for x in ['spoof','power','overlay','dualgpu','maintenance','logs','device']: nav(x)
        page.set_viewport_size({'width':1160,'height':660})
        nav('about')
        page.evaluate("document.body.classList.replace('theme-light','theme-dark')")
        capture('about-small')
        assert not errors,errors
        print('WebView page smoke checks passed')
    finally:
        print('JS errors',errors)
        b.close()
with sync_playwright() as p: run(p)
