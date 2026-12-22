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
    postMessage(m){window.sent.push(m);const reply=()=>window.deliver({kind:'res',id:m.id,action:m.action,payload:{ok:true,data:m.action==='unlock.query40'?(window.report40 || {result:'未发现 CMP 40HX',reason:'未发现 CMP 40HX',version:'3.1.0'}):
       m.action==='unlock.gen3'?{deviceKey:m.payload.deviceKey,accepted:true,link:{gen:3,width:8,maxGen:3,maxWidth:16,barMiB:256}}:
       m.action==='unlock.bench40'?{deviceKey:m.payload.deviceKey,diagnostic:window.diag40}:{}}});
       if (window.hold40 && m.action==='unlock.query40') window.finish40=reply;
       else setTimeout(reply,5);}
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
        # 此处只模拟完整宿主的操作；只读模式在后半段单独验证。
        evt('app.version',dict(samples['app.version'],preview=False))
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
        assert check('#view-about .about-avatar img').count()==3
        assert check('#aboutRepos img').count()==3
        for repo in samples['about.state']['repos']:
            link=check('.about-repo[data-key="'+repo['key']+'"]')
            link.hover()
            assert check('.hx-tip.show').inner_text()==repo['url']
            link.click()
            assert page.evaluate("sent.filter(e=>e.action==='about.open').at(-1).payload.key")==repo['key']
        assert page.evaluate("sent.some(m=>m.action==='about.load')")
        for field in ['authorFace','groupFace4','groupFace5']:
            assert check('#'+field).get_attribute('src')==samples['about.state'][field]
        capture('about')
        page.evaluate("Object.defineProperty(navigator,'clipboard',{configurable:true,value:{writeText:async s=>window.copied=s}})")
        assert page.evaluate("document.querySelector('#pcs2Launch img').naturalWidth===128")
        page.click('#pcs2Launch img')
        capture('pcs2')
        for key,code in [('123pan','fTk5'),('quark','cwBx'),('baidu','5mzw'),('lanzou','3bsc')]:
            row=check('.pcs-source[data-source="pcs2.'+key+'"]')
            assert row.locator('code').inner_text()==code
            row.locator('.pcs-copy').click()
            assert page.evaluate('window.copied')==code
            row.locator('.pcs-open').click()
            assert page.evaluate("sent.filter(e=>e.action==='about.open').at(-1).payload.key")=='pcs2.'+key
        page.keyboard.press('Escape')
        assert not check('#pcs2Dialog').is_visible()
        assert page.evaluate("document.activeElement.id==='pcs2Launch'")
        page.click('#pcs2Launch')
        page.mouse.click(10,100)
        assert not check('#pcs2Dialog').is_visible()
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
        assert check('#remove40').is_disabled()
        assert check('#gen40').is_disabled() and check('#bench40').is_disabled()
        page.click('#safetyCover')
        assert check('#btnUnlockInstall').is_enabled()
        page.click('#btnUnlockInstall')
        page.wait_for_selector('#preflight40[open]')
        assert '未发现 CMP 40HX' in check('#reason40').inner_text()
        capture('forty-blocked')
        page.evaluate("window.report40={version:'3.1.0',canInstall:false,reason:'系统盘已加密',deviceKey:'A'.repeat(64)}")
        page.click('[data-action="forty.retry"]')
        page.wait_for_function("document.querySelector('#preflight40').open && document.querySelector('#reason40').textContent.includes('已加密')")
        page.click('[data-action="forty.close"]')
        assert not page.evaluate("sent.some(m=>m.action==='unlock.install40')")
        # 90HX 状态尚未就绪，异步返回时不可合盖。相同查询只发一次。
        page.evaluate("window.hold40=true;window.report40={version:'3.1.0',canInstall:true,bootKey:'B'.repeat(64),bootName:'Boot4A41',deviceKey:'A'.repeat(64),result:'CMP 40HX'}")
        page.click('.seg-btn[data-card="40HX"]')
        page.click('#safetyCover')
        before=page.evaluate("sent.length")
        page.click('#btnUnlockInstall')
        assert page.evaluate("sent.length")==before
        page.evaluate("finish40()")
        page.wait_for_selector('#actionModal.open')
        assert 'v3.1.0' in check('#modalWhatChanges').inner_text()
        page.keyboard.press('Escape')
        page.click('#unlockToolRow [data-op=check]')
        page.click('#safetyCover')
        page.click('#btnUnlockInstall')
        page.click('.seg-btn[data-card="90HX"]')
        page.evaluate('finish40();window.hold40=false')
        assert not check('#actionModal.open').count()
        assert not page.evaluate("sent.some(m=>m.action==='unlock.install40')")
        page.click('.seg-btn[data-card="40HX"]')
        page.wait_for_function("document.querySelector('#status40').textContent==='可安排'")
        evt('unlock.state',{'firmware90':True,'export40Version':'3.1.0','has90':True,'mode':'None','isUefi':True,'secureBoot':False,'channels':[{'id':'A','available':True,'label':'UEFI 直启'}]})
        assert check('#btnUnlockInstall').inner_text().strip()=='40HX 一键解锁'
        assert check('#btnUnlockInstall').is_disabled()
        page.click('#export40')
        page.wait_for_function("sent.some(m=>m.action==='unlock.export40') && document.getElementById('btnUnlockInstall').disabled")
        fixture=dict(bootKey='C'*64,registered=True,bootName='Boot4A40',canInstall=True,canTrain=True,link=dict(gen=1,width=16,maxGen=3,maxWidth=16,barMiB=256),deviceKey='A'*64,canRemove=False,result='CMP 40HX · 0000:02:00.0 · 驱动正常 · VBIOS 90.06.67.00.06',reason='仅下次启动执行。请先备份并确认主板已启用 Above 4G Decoding。')
        page.evaluate('d=>window.report40=d',fixture)
        page.click('#unlockToolRow [data-op=check]')
        page.wait_for_function("document.getElementById('status40').textContent==='可安排'")
        capture('forty-ready')
        assert check('#gen40').is_enabled() and check('#bench40').is_enabled()
        page.click('#gen40')
        assert 'Gen3' in check('#modalTitle').inner_text()
        page.keyboard.press('Escape')
        assert not page.evaluate("sent.some(m=>m.action==='unlock.gen3')")
        page.click('#gen40')
        page.click('#modalConfirmBtn')
        page.wait_for_function("document.querySelector('#link40').textContent==='Gen3 ×8'")
        assert check('#gen40').is_disabled() and check('#lanes40 .lit').count()==8
        assert page.evaluate("sent.filter(m=>m.action==='unlock.gen3' && m.payload.intent==='request-gen3' && m.payload.deviceKey==='A'.repeat(64)).length===1")
        page.evaluate('d=>window.diag40=d',dict(gen=3,width=8,maxGen=3,barMiB=256,compute=True,int8=12.3,fp16=18.9,gsp='ON',rebar=False))
        page.click('#bench40')
        page.click('#modalConfirmBtn')
        page.wait_for_function("document.querySelector('#compute40').textContent==='算力通过'")
        assert '12.30 TOPS' in check('#int40').inner_text() and '18.90 TFLOPS' in check('#fp40').inner_text()
        assert '×8' in check('#outcome40').inner_text() and '未开启' in check('#rebar40').inner_text()
        capture('forty-gen3')
        page.evaluate('d=>window.diag40=d',dict(gen=2,width=16,compute=True))
        page.click('#bench40')
        page.click('#modalConfirmBtn')
        page.wait_for_function("document.querySelector('#outcome40').textContent.includes('尚未达到 Gen3')")
        assert check('#gen40').is_enabled() and check('#int40').inner_text()=='—'
        assert not page.evaluate("sent.some(m=>m.action==='unlock.install40')")
        page.click('#safetyCover')
        page.click('#btnUnlockInstall')
        assert 'v3.1.0' in check('#modalWhatChanges').inner_text()
        assert '复用已核对的 Boot4A40' in check('#modalWhatChanges').inner_text()
        assert '90.06.67.00.06' in check('#modalWhatChanges').inner_text()
        capture('forty-confirm')
        page.keyboard.press('Escape')
        assert check('#btnUnlockInstall').is_disabled()
        assert not page.evaluate("sent.some(m=>m.action==='unlock.install40')")
        page.click('#safetyCover')
        page.click('#btnUnlockInstall')
        page.evaluate('d=>window.report40=d',dict(fixture,canInstall=False,canRemove=True,pending=True,reason='已安排下次启动。请完整关机再开机。'))
        page.click('#modalConfirmBtn')
        page.wait_for_function("document.getElementById('status40').textContent==='已安排下次启动'")
        assert page.evaluate("sent.filter(m=>m.action==='unlock.install40' && m.payload.cardType==='40HX' && m.payload.deviceKey==='A'.repeat(64) && m.payload.bootKey==='C'.repeat(64) && m.payload.intent==='next-boot').length===1")
        assert check('#btnUnlockInstall').is_disabled()
        assert not page.evaluate("sent.some(m=>m.action==='unlock.install')")
        capture('forty-pending')
        assert check('#gen40').is_disabled()
        page.click('#remove40')
        assert '清理' in check('#modalTitle').inner_text()
        assert 'Boot4A40 会保留' in check('#modalWhatChanges').inner_text()
        page.evaluate('d=>window.report40=d',fixture)
        page.click('#modalConfirmBtn')
        page.wait_for_function("document.getElementById('status40').textContent==='可安排'")
        assert page.evaluate("sent.filter(m=>m.action==='unlock.remove40' && m.payload.intent==='remove-owned').length===1")
        page.click('#safetyCover')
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
        u=dict(samples['update.state'],latestVersion='7.2.3',hasUpdate=True,sha256='a'*64,checkedAt='12:00',origin='github',verified=True,signed=False)
        evt('update.state',u)
        assert check('#btnUpdateApply').is_disabled()
        evt('update.state',dict(u,signed=True,verified=False))
        assert check('#btnUpdateApply').is_enabled() and check('#releaseDot').is_visible()
        evt('settings.state',dict(updateSource='gitee'))
        assert check('#cfgUpdateSource + .hx-select-trigger').inner_text()=='Gitee'
        page.click('#cfgUpdateSource + .hx-select-trigger')
        page.click('.hx-select-menu.is-open [data-hx-index="3"]')
        page.wait_for_function("sent.some(msg=>msg.action==='settings.save' && msg.payload.updateSource==='gitcode')")
        evt('update.state',dict(u,signed=True,verified=True))
        page.wait_for_function("!document.querySelector('#btnUpdateApply').disabled")
        assert '安装并重启' in check('#btnUpdateApply').inner_text()
        evt('gpu.list',samples['gpu.list'])
        assert check('#btnUpdateApply').is_enabled()
        evt('app.version',dict(version='7.2.2',preview=True))
        assert check('#btnUpdateApply').is_disabled() and not check('#releaseDot').is_visible()
        nav('unlock')
        page.click('.seg-btn[data-card="40HX"]')
        page.wait_for_timeout(80)
        page.click('#safetyCover')
        assert check('#btnUnlockInstall').is_disabled() and check('#remove40').is_disabled() and check('#export40').is_disabled()
        nav('update')
        evt('update.state',dict(u,signed=True,verified=False,hasUpdate=False,fromMirror=True))
        assert '镜像' in check('#updateHasUpdateBadge').inner_text()
        for x in ['spoof','power','overlay','dualgpu','maintenance','logs','device']: nav(x)
        page.set_viewport_size({'width':1160,'height':660})
        nav('about')
        page.evaluate("document.body.classList.replace('theme-light','theme-dark')")
        capture('about-small')
        assert page.evaluate("document.querySelector('.about-foot').getBoundingClientRect().bottom<innerHeight")
        page.click('#pcs2Launch')
        capture('pcs2-dark')
        assert page.evaluate("document.querySelector('#pcs2Dialog').scrollHeight<=document.querySelector('#pcs2Dialog').clientHeight")
        page.click('.pcs-close')
        assert not errors,errors
        print('WebView page smoke checks passed')
    finally:
        print('JS errors',errors)
        b.close()
with sync_playwright() as p: run(p)
