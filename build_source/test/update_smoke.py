"""使用模拟桌面宿主复测更新流程。只加载本地页面，不联网或安装。"""
from pathlib import Path
import json
from playwright.sync_api import sync_playwright

root=Path(__file__).resolve().parent
out=root/'.artifacts'
with sync_playwright() as p:
    browser=p.chromium.launch(channel='msedge',headless=True)
    page=browser.new_page(viewport={'width':1160,'height':660})
    page.set_default_timeout(3500)
    errors=[]
    page.on('pageerror',lambda e:errors.append(str(e)))
    page.add_init_script("""window.sent=[];
    window.chrome=window.chrome||{};
    window.chrome.webview={
      addEventListener(type,fn){window.receive=m=>fn({data:m})},
      postMessage(msg){sent.push(msg)}
    };""")
    page.goto((root.parent/'web/index.html').as_uri())
    def evt(action,payload):
        page.evaluate("([action,payload])=>receive({kind:'evt',action,payload})",[action,payload])
    def count(action):
        return page.evaluate("a=>sent.filter(m=>m.action===a).length",action)
    def response(action,ok=True,data=None,code='NETWORK'):
        page.evaluate("""([action,payload])=>{
          const m=sent.filter(m=>m.action===action).at(-1);
          if(!m) throw Error(action);
          receive({kind:'res',id:m.id,action,payload})
        }""",[action,dict(ok=ok,data=data,error=None if ok else dict(message="模拟网络错误",code=code))])
    def capture(name):
        page.wait_for_timeout(410)
        page.screenshot(path=out/(name+'.png'))
    def check(action):
        page.wait_for_function("a=>sent.some(m=>m.action===a)",arg=action,timeout=7500)
    def click(sel): page.click(sel)
    def visible(sel): return page.locator(sel).is_visible()
    u=dict(currentVersion='7.1.1',latestVersion='7.2.0',origin='github',checkedAt='12:00',
           size=6485504,hasUpdate=True,verified=False,signed=True,sha256='b'*64,
           assetName='HX-Toolbox-v7.2.0.exe',releaseNotes='## 90HX Studio v7.2.0\n- 优化多显卡识别，改进实时温度与风扇转速显示。\n- 新增下载线路选择，支持自动切换镜像。\n- 修复部分设备上切换页面时的卡顿。')
    evt('app.version',dict(version='7.1.1',preview=False))
    evt('settings.state',dict(updateSource='auto'))
    saved=out/'ui.json'
    if saved.is_file():
        for event in json.loads(saved.read_text('utf8')):
            if event['action']=='about.state': evt('about.state',event['payload'])
    click('nav [data-page=about]')
    page.evaluate("document.body.classList.replace('theme-light','theme-dark')")
    capture('model-dark')
    assert page.locator('.hx-fan').count()==2
    read_angle="getComputedStyle(document.querySelector('.hx-fan')).transform"
    angle=page.evaluate(read_angle)
    page.wait_for_timeout(150)
    assert angle!=page.evaluate(read_angle)
    evt('window.activity',dict(moving=True,minimized=False))
    assert page.evaluate("getComputedStyle(document.querySelector('.hx-fan')).animationPlayState")=='paused'
    evt('window.activity',dict(moving=False,minimized=False))
    check('update.check')
    assert count('update.check')==1
    page.evaluate("document.querySelector('#actionModal').classList.add('open')")
    evt('update.state',u)
    response('update.check')
    assert not visible('#releaseDialog') and count('update.download')==0
    page.evaluate("document.querySelector('#actionModal').classList.remove('open')")
    page.wait_for_selector('#releaseDialog')
    assert '优化多显卡识别' in page.inner_text('#releaseNotes') and '##' not in page.inner_text('#releaseNotes')
    capture('update-popup')
    page.evaluate("document.body.classList.replace('theme-dark','theme-light')")
    capture('update-light')
    page.evaluate("document.body.classList.replace('theme-light','theme-dark')")
    click('#releaseLater')
    assert not visible('#releaseDialog') and visible('#releaseDot')
    click('nav [data-page=update]')
    click('#btnUpdateCheck')
    evt('update.state',u)
    response('update.check')
    assert not visible('#releaseDialog') and count('update.download')==0
    capture('update-ready')
    click('#btnUpdateApply')
    check('update.download')
    assert count('update.download')==1 and count('update.apply')==0
    page.evaluate("""()=>receive({kind:'prg',action:'update.download',id:sent.at(-1).id,payload:{percent:50,readBytes:3242752,totalBytes:6485504}})""")
    assert page.inner_text('#releasePercent')=='50%'
    capture('update-downloading')
    page.keyboard.press('Escape')
    assert visible('#releaseDialog')
    click('#releaseLater')
    response('update.cancel')
    evt('update.state',dict(u,verified=True))
    response('update.download')
    assert count('update.apply')==0 and not visible('#releaseDialog')
    evt('update.state',u)
    click('#btnUpdateApply')
    response('update.download',False)
    assert count('update.apply')==0 and visible('#releaseGo')
    click('#releaseGo')
    evt('update.state',dict(u,verified=True,sha256='c'*64))
    response('update.download')
    assert count('update.apply')==0 and '校验' in page.inner_text('#releaseHint')
    click('#releaseLater')
    click('#btnUpdateCheck')
    response('update.check',False)
    assert not visible('#releaseDialog')
    evt('update.state',dict(u,latestVersion='7.2.1',signed=False))
    assert not visible('#btnUpdateApply')
    click('#btnUpdateCheck')
    newer=dict(u,latestVersion='7.2.1',releaseNotes='- 模拟版本说明\n- <img src=x onerror=alert(1)>')
    evt('update.state',newer)
    response('update.check')
    assert visible('#releaseDialog') and not page.locator('#releaseNotes img').count()
    click('#releaseGo')
    evt('update.state',dict(newer,verified=True))
    response('update.download')
    check('update.apply')
    assert count('update.apply')==1 and page.evaluate("sent.at(-1).payload.version==='7.2.1'")
    response('update.apply',data=dict(restarting=True))
    assert '重启' in page.inner_text('#releaseTitle') and not visible('#releaseGo')
    assert not errors,errors
    print('自动检查、延迟弹窗、稍后、进度、取消、失败、摘要变化、成功安装握手均通过')
    browser.close()
