"""Browser regression suite. Only use locally built YuSwitch binaries."""

import argparse
import json
import os
import re
import shutil
import socket
import subprocess
import tempfile
import threading
import time
import traceback
import urllib.request
import uuid
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from playwright.sync_api import expect, sync_playwright

repo = Path(__file__).resolve().parents[2]

password = uuid.uuid4().hex


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


base = "http://127.0.0.1:" + str(free_port())

routes = [
    "/",
    "/services",
    "/pricing",
    "/groups",
    "/apikeys",
    "/users",
    "/playground",
    "/usage",
    "/logs",
    "/dispatch-trace",
    "/realtime",
    "/profit",
    "/settings",
    "/portal",
    "/admin/login",
    "/Error",
]


@contextmanager
def run(root, engine, exe):
    db = "test"
    env = dict(
        os.environ,
        ASPNETCORE_ENVIRONMENT="Production" if exe else "Development",
        YUSWITCH_ADMIN_PASSWORD=password,
    )
    with open(root / (db + "-server.log"), "w") as log:
        app = subprocess.Popen(
            ([exe] if exe else ["dotnet", "bin/Debug/net10.0/YuSwitch.dll"])
            + [
                "--headless",
                "--urls",
                base,
                "--Database:Path=" + str(root / (db + ".db")),
            ],
            cwd=root if exe else repo,
            env=env,
            stdout=log,
            stderr=log,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        try:
            for _ in range(60):
                if app.poll() is not None:
                    raise Exception("server exited")
                try:
                    with urllib.request.urlopen(base + "/health", timeout=1):
                        if (root / "test.db").exists():
                            break
                    time.sleep(0.2)
                except OSError:
                    time.sleep(0.2)
            else:
                raise RuntimeError("Server startup timed out")
            with sync_playwright() as pw:
                b = getattr(pw, engine).launch()
                print(engine, b.version, base, flush=True)
                try:
                    yield b
                finally:
                    b.close()
        finally:
            app.terminate()
            app.wait()


def check_table_headers(page):
    """Include fixed columns and tables inside dialogs on both UI stacks."""
    invalid = page.evaluate(
        """() => [...document.querySelectorAll('.ant-table-thead > tr > th')]
            .filter(th => th.getClientRects().length)
            .filter(th => {
                const css = getComputedStyle(th);
                const bg = css.backgroundColor;
                return parseFloat(css.fontSize) < 14 || Number(css.fontWeight) < 700 ||
                    bg === 'rgba(0, 0, 0, 0)' ||
                    bg === getComputedStyle(document.body).backgroundColor ||
                    bg === getComputedStyle(th.closest('.ant-table')).backgroundColor;
            }).map(th => th.textContent.trim())"""
    )
    assert not invalid, ("Table header style", invalid)


def capture(page, out, name):
    page.wait_for_timeout(450)
    check_table_headers(page)
    page.screenshot(
        path=out / (name + ".png"), full_page=True, animations="disabled", timeout=15000
    )
    row = page.evaluate(
        """() => ({title:document.title,overflow:document.documentElement.scrollWidth-innerWidth, buttons:document.querySelectorAll("button:not(.ant-btn):not([class*=ant-])").length,antd:document.querySelectorAll('[class^=ant-]').length,err:!!document.querySelector('#blazor-error-ui')?.offsetWidth, h:document.body.scrollHeight, x:[...document.querySelectorAll('body *')].filter(e=>e.offsetWidth&&e.getBoundingClientRect().right>innerWidth+2&&e.offsetWidth>35).slice(0,4).map(el=>el.className?.baseVal||el.className)})"""
    )
    row.update(
        page.evaluate("""() => ({
        brokenLabels:[...document.querySelectorAll('label[for]')].filter(l=>!l.control).map(l=>l.htmlFor),
        tables:[...document.querySelectorAll('.ant-table-content,.ant-table-body')].filter(el=>el.offsetWidth&&el.scrollWidth>el.clientWidth+1).map(el=>{
           el.scrollLeft=el.scrollWidth
           const moved=el.scrollLeft>0
           el.scrollLeft=0
           return moved
        })
    })""")
    )
    print(name, row, flush=True)
    assert not row["err"] and row["antd"] and row["title"] and row["overflow"] <= 0, row
    assert not row["brokenLabels"] and all(row["tables"]), row
    return row


def scan(b, root, name, mobile=False, theme="light"):
    out = root / name
    out.mkdir(exist_ok=True)
    ctx = b.new_context(
        viewport={"width": 390 if mobile else 1440, "height": 844 if mobile else 960},
        locale="zh-CN",
    )
    if theme == "dark":
        ctx.add_init_script("localStorage.setItem('eg-theme','dark')")
    page = ctx.new_page()
    errs = []
    data = {}
    page.on("pageerror", lambda e: errs.append(str(e)))
    page.on(
        "console", lambda m: errs.append(m.text[:420]) if m.type == "error" else None
    )
    page.on(
        "response",
        lambda r: errs.append(str(r.status) + " " + r.url) if r.status >= 400 else None,
    )
    for url in routes:
        errs.clear()
        page.goto(base + url, wait_until="load")
        page.wait_for_timeout(500)
        n = url.strip("/").replace("/", "-") or "home"
        data[n] = capture(page, out, n)
        data[n]["errors"] = errs.copy()
        if errs:
            print(errs[:2])
    (out / "results.json").write_text(
        json.dumps(data, ensure_ascii=False, indent=2), encoding="utf8"
    )
    assert not any(row["errors"] for row in data.values()), (
        "See results.json for page failures"
    )
    ctx.close()


def check_isolation(browser):
    """Model remote browsers behind the trusted loopback reverse proxy."""
    headers = {"X-Forwarded-For": "203.0.113.18"}
    admin = browser.new_context(extra_http_headers=headers)
    client = browser.new_context(extra_http_headers=headers)
    other = browser.new_context(extra_http_headers=headers)
    try:
        manage = admin.request
        api = client.request
        assert api.get(base + "/users").status == 401
        assert api.post(base + "/portal/login", form={}).status == 400
        assert (
            api.post(
                base + "/admin/login",
                headers={"Origin": "https://example.invalid"},
                form={},
            ).status
            == 403
        )
        assert "no-store" in api.get(base + "/portal").headers["cache-control"]
        assert "_blazor" not in api.get(base + "/portal").text()
        assert "blazor.web.js" not in api.get(base + "/admin/login").text()
        for name in ["js/public.js", "js/public.css"]:
            assert api.get(base + "/" + name).status != 200

        def register(ctx):
            body = {
                "email": uuid.uuid4().hex + "@example.com",
                "password": uuid.uuid4().hex,
            }
            assert ctx.request.post(base + "/client/auth/register", data=body).ok
            assert ctx.request.post(base + "/client/auth/login", data=body).ok
            return body

        member = register(client)
        register(other)
        assert api.post(base + "/admin/login", data=member).status == 403
        for endpoint in [
            "/admin/users",
            "/admin/export",
            "/_blazor/negotiate",
            "/users",
        ]:
            assert api.get(base + endpoint).status == 401
        assert api.post(base + "/_blazor/negotiate?negotiateVersion=1").status == 401
        assert not any(c["name"].startswith("eg_admin") for c in client.cookies())
        assert "blazor.webassembly" in api.get(base + "/portal").text()
        owner = api.get(base + "/client/auth/me").json()["id"]
        key = api.post(
            base + "/client/auth/api-keys", data={"name": "isolated-key"}
        ).json()
        path = base + "/client/auth/api-keys/" + str(key["id"])
        assert other.request.put(path, data={"enabled": False}).status == 404
        assert other.request.delete(path).status == 404
        assert other.request.get(base + "/client/auth/api-keys").json()["items"] == []
        stale = {"X-Portal-User": str(owner)}
        assert (
            other.request.post(
                base + "/client/auth/api-keys", headers=stale, data={}
            ).status
            == 401
        )
        assert (
            other.request.post(base + "/client/auth/logout", headers=stale).status
            == 401
        )
        assert other.request.get(base + "/client/auth/me").ok
        assert api.get(base + "/client/auth/api-keys").json()["items"][0]["enabled"]
        assert api.delete(path).ok
        assert manage.post(
            base + "/admin/login", data={"account": "admin", "password": password}
        ).ok
        assert manage.get(base + "/admin/users").ok
        assert manage.get(base + "/client/auth/me").status == 401
        assert "blazor.webassembly" not in manage.get(base + "/portal").text()
        assert manage.post(base + "/admin/logout").ok
        assert manage.get(base + "/admin/users").status == 401
        assert api.get(base + "/client/auth/me").ok
        # Configure the fallback token only on this run's local, disposable server.
        local = browser.new_context()
        token = uuid.uuid4().hex
        try:
            assert local.request.put(
                base + "/admin/settings", data={"admin_token": token}
            ).ok
            page = admin.new_page()
            page.goto(base + "/admin/login")
            page.get_by_role("link", name="管理令牌").click()
            expect(page.locator("#tok")).to_have_js_property("type", "password")
            page.locator("#tok").fill(token)
            page.locator("form button[type=submit]").click()
            expect(page.locator(".nav-scrollable")).to_be_visible()
            assert manage.get(base + "/admin/users").ok
            assert manage.get(base + "/client/auth/me").status == 401
            page.close()
            assert manage.post(base + "/admin/logout").ok
            assert manage.get(base + "/admin/users").status == 401
        finally:
            local.request.put(base + "/admin/settings", data={"admin_token": ""})
            local.close()
        print("PASS remote session and ownership isolation", flush=True)
    finally:
        admin.close()
        client.close()
        other.close()


def check_navigation(browser, root):
    name = "navigation"
    out = root / name
    out.mkdir(exist_ok=True)
    errors = []
    for mobile in [False, True]:
        page = browser.new_page(
            viewport=dict(width=390 if mobile else 1366, height=844 if mobile else 800),
            locale="zh-CN",
        )
        page.set_default_timeout(5500)
        page.on("pageerror", lambda e: errors.append(str(e)[:200]))
        page.on(
            "console",
            lambda m: errors.append(m.text[:200]) if m.type == "error" else None,
        )
        page.on(
            "response",
            lambda r: errors.append(str(r.status) + " " + r.url)
            if r.status >= 400
            else None,
        )
        try:
            page.goto(base + "/")
            page.wait_for_timeout(900)
            if not mobile:
                page.set_viewport_size(dict(width=2560, height=1080))
                expect(page.locator("article.content")).to_be_visible()
                assert page.evaluate(
                    """() => document.querySelector('article.content').offsetWidth
                        === document.querySelector('main').clientWidth"""
                )
                page.set_viewport_size(dict(width=1366, height=800))
                for asset in [
                    "_content/AntDesign/css/ant-design-blazor.css",
                    "_content/AntDesign/js/ant-design-blazor.js",
                    "public.css",
                    "table-headers.css",
                    "js/eg.js",
                    "_framework/blazor.web.js",
                    "YuSwitch.styles.css",
                ]:
                    res = page.request.get(base + "/" + asset)
                    assert res.ok and len(res.body()) > 500, (asset, res.status)
                page.locator(".rail-toggle").click()
                expect(page.locator("html")).to_have_attribute("data-rail", "collapsed")
                capture(page, out, "rail")
                page.locator(".rail-toggle").click()
                page.locator(".eg-theme-toggle").click()
                expect(page.locator("html")).to_have_attribute("data-theme", "dark")
                page.reload()
                page.wait_for_timeout(600)
                expect(page.locator("html")).to_have_attribute("data-theme", "dark")
                page.locator(".eg-theme-toggle").click()
                expect(page.locator("html")).to_have_attribute("data-theme", "light")
            for url in routes[1:13] + ["/"]:
                if mobile:
                    page.locator(".mobile-trigger button").click()
                    expect(page.locator("#app-menu")).to_be_visible()
                    if url == "/services":
                        capture(page, out, "menu")
                page.locator('#app-menu a[href="' + url[1:] + '"]').click()
                expect(page).to_have_url(base + url)
                expect(page.locator("article h1").first).to_be_visible()
                expect(page.locator("#app-menu a.active")).to_have_attribute(
                    "href", url[1:]
                )
                if mobile:
                    expect(page.locator("#app-menu")).to_be_hidden()
                expect(page.locator("#blazor-error-ui")).to_be_hidden()
                if url == "/apikeys":
                    page.locator(".ant-collapse-header").first.click()
                    expect(page.locator(".ant-collapse pre")).to_be_visible()
                if mobile and url in ("/apikeys", "/services", "/groups", "/users"):
                    page.locator(".eg-pagehead .ant-btn-primary").first.click()
                    expect(
                        page.locator(".ant-modal:visible,.ant-drawer:visible").first
                    ).to_be_visible()
                    capture(page, out, "mobile-" + url[1:])
                    page.locator(
                        ".ant-modal-close:visible,.ant-drawer-close:visible"
                    ).first.click()
                    page.wait_for_timeout(450)
            assert not errors, errors[:4]
        except Exception:
            print(errors[:4], flush=True)
            page.screenshot(path=out / "error.png")
            raise
        finally:
            page.close()
        print("Navigation OK", mobile, flush=True)


bodies = []


class Upstream(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def do_GET(self):
        body = json.dumps(dict(data=[dict(id="qa-chat")])).encode()
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["content-length"])))
        bodies.append(body)
        stream = body.get("stream", False)
        msg = dict(role="assistant", content="OK local test")
        reply = dict(
            id="chatcmpl-test",
            object="chat.completion",
            model="qa-chat",
            choices=[dict(index=0, message=msg, finish_reason="stop")],
            usage=dict(prompt_tokens=100, completion_tokens=40, total_tokens=140),
        )
        if stream:
            reply["object"] = "chat.completion.chunk"
            reply["choices"][0]["delta"] = reply["choices"][0].pop("message")
            result = "data: " + json.dumps(reply) + "\n\ndata: [DONE]\n\n"
        else:
            result = json.dumps(reply)
        self.send_response(200)
        self.send_header(
            "Content-Type", "text/event-stream" if stream else "application/json"
        )
        self.end_headers()
        self.wfile.write(result.encode())


def workflows(b, out, server):
    out.mkdir(exist_ok=True)
    ctx = b.new_context(viewport={"width": 1440, "height": 960}, locale="zh-CN")
    p = ctx.new_page()
    p.set_default_timeout(8000)
    errors = []
    p.on("pageerror", lambda e: errors.append(str(e)[:260]))
    p.on(
        "console", lambda m: errors.append(m.text[:280]) if m.type == "error" else None
    )
    p.on(
        "response",
        lambda r: errors.append(str(r.status) + " " + r.url)
        if r.status >= 400
        else None,
    )

    def goto(path):
        res = p.goto(base + "/" + path)
        assert res.status == 200, (path, res.status)
        p.wait_for_timeout(650)

    def shot(name):
        p.wait_for_timeout(410)
        p.screenshot(
            path=out / (name + ".png"),
            animations="disabled",
            full_page=not p.locator(".ant-modal:visible,.ant-drawer:visible").count(),
        )
        assert not p.locator("#blazor-error-ui:visible").count()
        print("PASS", name, flush=True)

    def click(name, parent=None):
        (parent or p).locator("button:visible").filter(
            has_text=re.compile(r"^\s*" + r"\s*".join(map(re.escape, name)) + r"\s*$")
        ).first.click()
        p.wait_for_timeout(280)

    def tab(name):
        p.locator(".ant-tabs-tab:visible").filter(has_text=name).first.click()
        p.wait_for_timeout(300)

    def fill(selector, value):
        el = p.locator(selector).first if isinstance(selector, str) else selector
        if el.locator("input").count():
            el = el.locator("input").first
        el.fill(value)
        el.press("Tab")
        p.wait_for_timeout(130)

    def choose(el, option):
        el.click()
        p.locator(".ant-select-item-option:visible").filter(
            has_text=option
        ).first.click()
        p.wait_for_timeout(300)

    def get(path):
        return ctx.request.get(base + "/admin/" + path).json()

    def row(text):
        return p.locator("tbody tr").filter(has_text=text).first

    def modal():
        return p.locator(".ant-modal:visible").last

    def close():
        modal().locator(".ant-modal-close").click()
        p.wait_for_timeout(400)

    def editService():
        goto("services")
        click("新建服务")
        panel = p.locator(".ant-drawer")
        fill(panel.locator("input.ant-input").first, "云端测试服务")
        fill(
            'input[placeholder="https://api.example.com/v1"]',
            f"http://127.0.0.1:{server.server_port}/v1",
        )
        fill('input[placeholder="sk-..."]', "qa-placeholder")
        fill(panel.locator("input.ant-input-number-input").first, "0.75")
        shot("service-basic")
        for i, title in enumerate(["限额", "模型重定向", "模型映射", "联网搜索"]):
            tab(title)
            shot("service-tab" + str(i))
        tab("基础")
        click("保存", panel)
        assert get("services")[0]["costMultiplier"] == 0.75
        shot("services")
        click("编辑", row("云端测试服务"))
        click("保存", panel)
        assert get("services")[0]["costMultiplier"] == 0.75
        click("模型", row("云端测试服务"))
        fill('input[placeholder="模型名称 (客户端)"]', "qa-chat")
        fill('input[placeholder="别名 (逗号分隔)"]', "qa-alias")
        click("添加模型")
        shot("models")
        assert get("services")[0]["models"][0]["modelName"] == "qa-chat"
        click("编辑", modal())
        shot("model-edit")
        click("保存", modal())
        close()
        assert get("services")[0]["models"][0]["modelName"] == "qa-chat"

    def users():
        goto("users")
        click("新建用户")
        click("创建")
        expect(p.locator(".invalid-feedback").first).to_be_visible()
        shot("new-user-invalid")
        fill("#cEmail", "billing@example.com")
        fill("#cPassword", "dummy-test-123")
        fill("#cInitBalance", "25")
        click("创建")
        r = row("billing@example.com")
        expect(r).to_be_visible()
        click("编辑", r)
        shot("edit-user")
        click("取消", modal())
        click("充值/调账", r)
        fill("#adjAmount", "12.5")
        shot("adjust")
        click("确认入账", modal())
        click("流水", r)
        shot("ledger")
        close()
        click("订阅", r)
        shot("user-subscriptions")
        close()
        u = next(u for u in get("users") if u["email"] == "billing@example.com")
        assert u["balance"] == 375000000000, u["balance"]

    def groups():
        goto("groups")
        click("新建分组")
        fill("#gName", "取消的分组")
        label = modal().locator(".console-switch-label").filter(has_text="专属分组")
        label.locator("span").last.click()
        expect(label.get_by_role("switch")).to_have_attribute("aria-checked", "true")
        click("取消", modal())
        expect(row("取消的分组")).to_have_count(0)
        click("新建分组")
        expect(label.get_by_role("switch")).to_have_attribute("aria-checked", "false")
        fill("#gName", "标准分组")
        shot("new-group")
        click("保存", modal())
        expect(row("标准分组")).to_be_visible()
        click("用户倍率", row("标准分组"))
        shot("user-rates")
        close()
        click("新建分组")
        fill("#gName", "订阅分组")
        choose(modal().locator(".ant-select").first, "subscription")
        shot("subscription-group")
        click("保存", modal())
        tab("订阅套餐")
        click("新建套餐")
        choose(modal().locator(".ant-select").first, "订阅分组")
        fill("#pName", "测试月卡")
        shot("new-plan")
        click("保存", modal())
        expect(row("测试月卡")).to_be_visible()
        shot("plans")

    def keys():
        goto("apikeys")
        click("新建 Key")
        form = modal()
        fill(form.locator("input.ant-input").first, "测试密钥")
        choose(form.locator(".ant-select").nth(0), "billing@example.com")
        choose(form.locator(".ant-select").nth(1), "标准分组")
        fill("#maxConcurrent", "3")
        shot("new-key")
        click("保存", form)
        r = row("测试密钥")
        expect(r).to_be_visible()
        k = get("apikeys")[0]
        assert k["groupId"] and k["userId"] and k["maxConcurrency"] == 3
        k.update(
            quotaLimit=900000000000,
            rateLimit5h=200000000000,
            rateLimit1d=400000000000,
            rateLimit7d=800000000000,
        )
        assert ctx.request.put(base + "/admin/apikeys/" + str(k["id"]), data=k).ok
        goto("apikeys")
        click("编辑", r)
        click("保存", form)
        for enabled in [False, True]:
            r.locator(".ant-switch").click()
            p.wait_for_timeout(500)
            after = get("apikeys")[0]
            for kf in [
                "quotaLimit",
                "groupId",
                "userId",
                "maxConcurrency",
                "rateLimit5h",
                "rateLimit1d",
                "rateLimit7d",
            ]:
                assert after[kf] == k[kf], kf
            assert after["enabled"] == enabled
        shot("key-roundtrip")
        r.locator('button[aria-label="删除 API Key"]').click()
        shot("confirm-delete")
        click("取消", modal())
        assert get("apikeys")

    def playground():
        goto("playground")
        choose(p.locator(".pg-config .ant-select").nth(1), "qa-alias")
        click("发送")
        expect(p.locator(".pg-response")).to_contain_text("OK local test")
        assert [m["role"] for m in bodies[-1]["messages"] if m["role"] != "system"] == [
            "user"
        ]
        shot("playground-stream")
        click("清空")
        p.locator(".pg-switches .ant-switch").first.click()
        click("发送")
        expect(p.locator(".pg-response")).to_contain_text("OK local test")
        shot("playground-json")
        assert [m["role"] for m in bodies[-1]["messages"] if m["role"] != "system"] == [
            "user"
        ]
        fill('textarea[placeholder="说点什么..."]', "followup")
        click("发送")
        expect(p.locator(".pg-response")).to_contain_text("OK local test")
        assert [m["role"] for m in bodies[-1]["messages"] if m["role"] != "system"] == [
            "user",
            "assistant",
            "user",
        ]
        click("Anthropic")
        click("清空")
        click("发送")
        expect(p.locator(".pg-response")).to_contain_text("OK local test")
        shot("playground-anthropic")

    def observe():
        for path in ["", "usage", "logs", "dispatch-trace", "realtime", "profit"]:
            goto(path)
            shot(path or "home")
            if path in ("", "usage", "logs"):
                choose(p.locator(".eg-filterbar .ant-select").first, "最近 6 小时")
                click("查询")
                click("重置")
            if path == "logs":
                choose(p.locator(".eg-filterbar .ant-select").last, "失败")
                click("查询")
                expect(p.locator(".ant-table-row-expand-icon")).to_have_count(0)
                click("重置")
                p.locator(".ant-table-row-expand-icon").first.click()
                expect(p.locator(".eg-logdetail2")).to_be_visible()
                shot("log-detail")
            if path == "profit":
                for n in ["按模型", "按分组", "按用户", "亏损"]:
                    tab(n)
                    shot("profit-" + n)

    def pricing():
        goto("pricing")
        fill("#catModel", "qa-chat")
        fill("#catIn", "8")
        fill("#catOut", "24")
        click("保存至价目表")
        fill('input[placeholder="搜索价目表模型..."]', "qa-chat")
        expect(row("qa-chat")).to_be_visible()
        shot("catalog")
        click("导入 LiteLLM JSON")
        # Wait for the animated dialog to accept real pointer input before
        # pasting. A bare fill can target the still-mounting textarea.
        field = modal().locator("textarea#litellmJson")
        field.click()
        payload = json.dumps(
            {
                "qa-import": {
                    "input_cost_per_token": 0.000004,
                    "output_cost_per_token": 0.000012,
                }
            }
        )
        fill(field, payload)
        shot("import-catalog")
        expect(field).to_have_value(payload)
        click("开始导入", modal())
        expect(modal()).to_have_count(0)
        fill('input[placeholder="搜索价目表模型..."]', "qa-import")
        expect(row("qa-import")).to_be_visible()
        shot("imported-catalog")
        tab("服务商模型覆盖")
        click("改价")
        shot("override-pricing")
        click("取消")

    def settings():
        goto("settings")
        tab("监听")
        port = get("settings")["listen_port"]
        fill('input[placeholder="5078"]', "70000")
        click("保存")
        expect(p.locator(".eg-toast-wrap")).to_contain_text("65535")
        shot("invalid-port")
        tab("基础信息")
        fill(
            "#sec-basic input.ant-input"
            if p.locator("#sec-basic").count()
            else "input.ant-input",
            "测试网关",
        )
        click("保存")
        assert get("settings")["listen_port"] == port
        expect(p.locator(".brand-name")).to_have_text("测试网关")
        click("恢复默认")
        expect(p.locator(".brand-name")).not_to_have_text("测试网关")
        p.locator(".ant-radio-wrapper").nth(1).click()
        expect(p.locator('input[placeholder="🚀"]')).to_be_visible()
        shot("logo")
        p.locator(".ant-radio-wrapper").first.click()
        for i, name in enumerate(
            ["监听", "检查更新", "联网搜索", "健康探测", "负载均衡", "配置备份"]
        ):
            tab(name)
            shot("settings-" + str(i))
            if name == "联网搜索":
                fill('input[type="password"]', "qa-local-key-123456")
                click("保存搜索密钥")
                expect(
                    p.locator('button[aria-label="清除 Tavily API Key"]')
                ).to_be_visible()
            if name == "健康探测":
                p.locator(".console-help-trigger").first.click()
                shot("help")
                p.locator("h1").click()
                expect(p.locator(".ant-popover:visible")).to_have_count(0)

    def check_confirmation(expected):
        text = modal().locator(".ant-modal-body")
        expect(text).to_contain_text(expected)
        # Confirm that no notification is painted over any part of the text.
        assert text.evaluate("""element => {
            const box = element.getBoundingClientRect();
            return [...document.querySelectorAll('.ant-message-notice-content')].every(notice => {
                const n = notice.getBoundingClientRect();
                return n.bottom <= box.top || n.top >= box.bottom ||
                       n.right <= box.left || n.left >= box.right;
            });
        }"""), "A notification obscured the confirmation"

    def portal():
        goto("admin/login")
        expect(p.locator("#acc")).to_be_visible()
        shot("admin-login")
        fill("#acc", "admin")
        fill("#pwd", password)
        click("账号密码登录")
        expect(p.locator(".nav-scrollable")).to_be_visible()
        assert any(c["name"] == "eg_admin_session" for c in ctx.cookies())
        p.locator('a[href="/admin/logout"]').click()
        expect(p.locator("#acc")).to_be_visible()
        assert not any(c["name"] == "eg_admin_session" for c in ctx.cookies())
        goto("portal")
        p.get_by_role("link", name="注册账号").click()
        fill("#account", "portal@example.com")
        fill("#password", "local-qa-password")
        click("注册并登录")
        expect(p.locator(".metrics")).to_be_visible(timeout=15000)
        shot("portal-registered")
        click("退出登录")
        fill("#account", "billing@example.com")
        fill("#password", "dummy-test-123")
        click("登录")
        expect(p.locator(".metrics")).to_be_visible(timeout=15000)
        fill("#name", "用户密钥")
        click("生成 Key")
        expect(row("用户密钥")).to_be_visible()
        shot("portal-keys")
        click("停用", row("用户密钥"))
        click("启用", row("用户密钥"))
        click("删除", row("用户密钥"))
        shot("portal-delete")
        check_confirmation("用户密钥")
        click("删除", modal())
        expect(row("用户密钥")).to_have_count(0)

        def balance():
            return next(
                u["balance"]
                for u in get("users")
                if u["email"] == "billing@example.com"
            )

        before = balance()
        tab("订阅套餐")
        click("购买/续期")
        shot("portal-buy")
        check_confirmation("¥20.00")
        with p.expect_request("**/client/subscriptions/purchase") as purchase:
            click("确认购买", modal())
        expect(row("订阅分组")).to_be_visible()
        payload = purchase.value.post_data_json
        assert payload["operationId"] and payload["planVersion"]
        assert ctx.request.post(
            base + "/client/subscriptions/purchase", data=payload
        ).ok
        shot("portal-subs")
        assert before - balance() == 200000000000
        for i, n in enumerate(["模型与单价", "调用记录", "余额流水"]):
            tab(n)
            shot("portal-panel" + str(i))
        p.reload()
        expect(p.locator(".metrics")).to_be_visible(timeout=15000)
        click("退出登录")
        expect(p.locator("#account")).to_be_visible()

    failed = []
    for fn in [
        editService,
        users,
        groups,
        keys,
        pricing,
        playground,
        observe,
        settings,
        portal,
    ]:
        try:
            fn()
        except Exception as e:
            failed.append(fn.__name__)
            print(
                "FAIL",
                fn.__name__,
                str(e)[:320],
                traceback.format_exc().split('File "')[-2][:160]
                if len(traceback.format_exc().split('File "')) > 1
                else "",
                flush=True,
            )
            p.screenshot(path=out / ("error-" + fn.__name__ + ".png"))
            (out / ("error-" + fn.__name__ + ".txt")).write_text(
                traceback.format_exc(), encoding="utf8"
            )
        finally:
            if errors:
                failed.append(fn.__name__ + " console")
                print("CONSOLE", errors[:3], flush=True)
                errors.clear()
    ctx.close()
    print("FAILED", failed, flush=True)
    return failed


def portal_views(b, root, name, mobile, dark):
    p = b.new_page(
        viewport=dict(width=390 if mobile else 1440, height=844 if mobile else 960),
        locale="zh-CN",
    )
    if dark:
        p.add_init_script("localStorage.setItem('eg-theme','dark')")
    errors = []
    p.on("pageerror", lambda e: errors.append(str(e)))
    p.on(
        "console", lambda m: errors.append(m.text[:200]) if m.type == "error" else None
    )
    p.on(
        "response",
        lambda r: errors.append(str(r.status) + " " + r.url)
        if r.status >= 400
        else None,
    )
    p.goto(base + "/portal")
    p.locator("#account").fill("billing@example.com")
    p.locator("#password").fill("dummy-test-123")
    p.locator("button[type=submit]").click()
    expect(p.locator(".metrics")).to_be_visible(timeout=15000)
    for i, label in enumerate(
        ["我的 API Keys", "订阅套餐", "模型与单价", "调用记录", "余额流水"]
    ):
        tab = p.locator(".ant-tabs-tab").filter(has_text=label).first
        tab = tab.locator("[role=tab]")
        tab.focus()
        tab.press("Enter")
        expect(tab).to_have_attribute("aria-selected", "true", timeout=2500)
        capture(p, root / name, "portal-" + str(i))
    p.close()
    assert not errors, errors


def check_log_expansion(page):
    """The expanded colspan must not affect ScrollX=max-content column sizing."""
    table = page.locator(".eg-table-wrap")
    toggle = table.locator(".ant-table-row-expand-icon").first
    detail = table.locator(".eg-logdetail2:visible")

    def widths():
        return table.evaluate(
            """wrap => [
                wrap.querySelector('.ant-table-content').scrollWidth,
                ...Array.from(wrap.querySelectorAll('thead th'), th => th.offsetWidth)
            ]"""
        )

    for width in (1440, 390):
        page.set_viewport_size(dict(width=width, height=960))
        expect(toggle).to_be_visible()
        toggle.hover()
        before = widths()
        toggle.click()
        expect(detail).to_be_visible()
        expect(detail.locator(".eg-detail-box").first).to_contain_text("P" * 512)
        assert widths() == before
        assert detail.evaluate(
            """el => {
                const wrap = el.closest('.eg-table-wrap').getBoundingClientRect();
                const rect = el.getBoundingClientRect();
                return rect.left >= wrap.left - 1 && rect.right <= wrap.right + 1 &&
                    [el, ...el.querySelectorAll('.eg-detail-box')].every(
                        node => node.scrollWidth <= node.clientWidth + 1);
            }"""
        )
        toggle.click()
        expect(detail).to_have_count(0)
        assert widths() == before
    page.set_viewport_size(dict(width=1440, height=960))


def history_checks(b, root, server):
    """Only run against the disposable DB seeded by workflows()."""
    import sqlite3
    from concurrent.futures import ThreadPoolExecutor
    from datetime import datetime

    out = root / "history"
    out.mkdir(exist_ok=True)
    p = b.new_page(viewport=dict(width=1440, height=960), locale="zh-CN")
    p.set_default_timeout(8000)
    errors = []
    p.on("pageerror", lambda e: errors.append(str(e)))
    p.on(
        "console",
        lambda m: (
            errors.append(m.text[:220])
            if m.type == "error" and "Failed to load resource" not in m.text
            else None
        ),
    )
    db = sqlite3.connect(root / "test.db", timeout=10)
    uid, key = db.execute(
        "SELECT UserId,KeyValue FROM ApiKeys WHERE Name='测试密钥'"
    ).fetchone()
    assert db.execute("SELECT ServerUrl FROM Services WHERE Enabled=1").fetchall() == [
        (f"http://127.0.0.1:{server.server_port}/v1",)
    ]
    p.goto(base + "/logs")
    expect(p.locator(".ant-table-row").first).to_be_visible()
    initial = db.execute("SELECT count(*) FROM UsageLogs").fetchone()[0]

    def send(i):
        req = urllib.request.Request(
            base + "/v1/chat/completions",
            json.dumps(
                dict(
                    model="qa-alias",
                    messages=[dict(role="user", content="parallel " + str(i))],
                )
            ).encode(),
            headers={
                "Content-Type": "application/json",
                "Authorization": "Bearer " + key,
            },
        )
        with urllib.request.urlopen(req, timeout=20) as res:
            assert res.status == 200 and json.load(res)["choices"]

    with ThreadPoolExecutor(max_workers=2) as pool:
        list(pool.map(send, range(12)))
    expect(p.locator(".ant-table-row")).to_have_count(initial + 12, timeout=12000)
    capture(p, out, "live")
    p.goto("about:blank")
    # Force collisions on every display field originally used in the row key.
    with db:
        fields = [
            r[1]
            for r in db.execute("PRAGMA table_info(UsageLogs)")
            if r[1] not in {"Id", "Timestamp", "RequestId", "IdempotencyKey"}
        ]
        cols = ",".join(fields)
        stamp = datetime.now().strftime("%Y-%m-%d %H:%M:%S.%f")
        for i in range(111):
            ref = f"qa-{i:03}"
            db.execute(
                f"INSERT INTO UsageLogs ({cols},Timestamp,RequestId,IdempotencyKey) "
                f"SELECT {cols},?,?,? FROM UsageLogs WHERE UserId=? ORDER BY Id LIMIT 1",
                (stamp, ref, ref, uid),
            )
            db.execute(
                "INSERT INTO CreditLedger (UserId,AmountCents,Kind,Reference,Note,CreatedAt) "
                "VALUES (?,0,'test',?,'分页校验',CURRENT_TIMESTAMP)",
                (uid, ref),
            )
        db.execute(
            "UPDATE UsageLogs SET PromptPreview=?,ResponsePreview=?,Error=? WHERE RequestId='qa-110'",
            ("Long request " * 80 + "\n" + "P" * 512, "响应" * 512, "E" * 200),
        )
    logs, credits = [
        db.execute(f"SELECT count(*) FROM {table} WHERE UserId=?", (uid,)).fetchone()[0]
        for table in ["UsageLogs", "CreditLedger"]
    ]
    db.close()
    print("history totals", logs, credits, flush=True)
    p.goto(base + "/logs")
    expect(p.locator(".page:not([inert])")).to_be_visible()
    rows = p.locator(".ant-table-row:visible")
    expect(rows).to_have_count(100)
    check_log_expansion(p)
    capture(p, out, "logs-first")
    p.locator(".ant-pagination-item-2").click()
    expect(rows).to_have_count(logs - 100)
    capture(p, out, "logs-last")
    p.set_viewport_size(dict(width=390, height=844))
    capture(p, out, "logs-mobile")
    p.set_viewport_size(dict(width=1440, height=960))
    p.goto(base + "/users")
    expect(p.locator(".page:not([inert])")).to_be_visible()
    p.locator("tr").filter(has_text="billing@example.com").get_by_text(
        "流水", exact=True
    ).click()
    modal = p.locator(".ant-modal:visible")
    expect(modal.get_by_text("qa-110", exact=True)).to_be_visible()
    capture(p, out, "ledger-first")
    last = (credits + 9) // 10
    modal.locator(f".ant-pagination-item-{last}").click()
    expect(modal.locator(".ant-table-row")).to_have_count((credits - 1) % 10 + 1)
    expect(modal.get_by_text("qa-110", exact=True)).to_have_count(0)
    capture(p, out, "ledger-last")
    assert modal.evaluate("el => el.contains(document.activeElement)")
    p.keyboard.press("Escape")
    expect(modal).to_have_count(0)

    # Fault injection is confined to this run's temporary, disposable database.
    with sqlite3.connect(root / "test.db") as fixture:
        fixture.execute("ALTER TABLE CreditLedger RENAME TO CreditLedgerOffline")
        try:
            p.locator("tr").filter(has_text="billing@example.com").get_by_text(
                "流水", exact=True
            ).click()
            expect(modal.get_by_text("余额流水加载失败。", exact=True)).to_be_visible()
            capture(p, out, "ledger-failed")
        finally:
            fixture.execute("ALTER TABLE CreditLedgerOffline RENAME TO CreditLedger")
    fixture.close()
    modal.locator("button").filter(has_text=re.compile("重\\s*试")).click()
    expect(modal.get_by_text("qa-110", exact=True)).to_be_visible()
    p.set_viewport_size(dict(width=390, height=844))
    capture(p, out, "ledger-mobile")
    p.set_viewport_size(dict(width=1440, height=960))

    def login(email, pwd):
        p.locator("#account").fill(email)
        p.locator("#password").fill(pwd)
        p.locator("#password").press("Enter")
        expect(p.locator(".metrics")).to_be_visible(timeout=15000)

    def tab(label):
        t = p.get_by_role("tab", name=label)
        t.press("Enter")
        expect(t).to_have_attribute("aria-selected", "true")

    p.goto(base + "/portal")
    login("billing@example.com", "dummy-test-123")
    p.route("**/client/usage-logs?*", lambda r: r.fulfill(status=503, json={}), times=1)
    tab("调用记录")
    retry = p.locator(".ant-alert button")
    expect(retry).to_be_visible()
    capture(p, out, "retry")
    retry.press("Enter")
    panel = p.locator(".portal-panel")
    for label, total, name in [
        ("调用记录", logs, "usage"),
        ("余额流水", credits, "credits"),
    ]:
        tab(label)
        expect(panel.locator(".ant-table-row")).to_have_count(10)
        if name == "credits":
            expect(panel.get_by_text("qa-110", exact=True)).to_be_visible()
        last = (total + 9) // 10
        panel.locator(f".ant-pagination-item-{last}").press("Enter")
        expect(panel.locator(f".ant-pagination-item-{last}")).to_have_class(
            re.compile("active")
        )
        expect(panel.locator(".ant-table-row")).to_have_count((total - 1) % 10 + 1)
        capture(p, out, name + "-last")
        p.set_viewport_size(dict(width=390, height=844))
        capture(p, out, name + "-mobile")
        p.set_viewport_size(dict(width=1440, height=960))
    assert p.request.post(base + "/client/auth/logout").ok
    panel.locator(".ant-pagination-item-1").click()
    expect(p.locator("#account")).to_be_visible()
    expect(p.locator(".metrics")).to_have_count(0)
    login("portal@example.com", "local-qa-password")
    tab("调用记录")
    expect(panel.get_by_text("暂无调用记录")).to_be_visible()
    capture(p, out, "second-user")
    assert not errors, errors
    p.close()


def adjustment_checks(b, root):
    """Exercise touch input and delayed writes on this run's private database."""
    import sqlite3

    out = root / "adjustments"
    out.mkdir()
    p = b.new_page(viewport=dict(width=360, height=740), locale="zh-CN", has_touch=True)
    p.set_default_timeout(6000)
    errors = []
    p.on("pageerror", lambda e: errors.append(str(e)))
    p.goto(base + "/users")
    p.wait_for_timeout(800)

    def button(name, target=None):
        return (
            (target or p)
            .locator("button:visible")
            .filter(
                has_text=re.compile(
                    r"^\s*" + r"\s*".join(map(re.escape, name)) + r"\s*$"
                )
            )
            .first
        )

    modal = p.locator(".ant-modal:visible").first
    button("新建用户").tap()
    p.locator("#cEmail").fill("qa-user@example.com")
    p.locator("#cPassword").fill("dummy-test-123")
    button("创建", modal).scroll_into_view_if_needed()
    capture(p, out, "create")
    button("创建", modal).tap()
    row = p.locator("tr").filter(has_text="qa-user@example.com").first
    expect(row).to_be_visible()
    expect(p.locator(".eg-toast-wrap .ant-alert")).to_have_count(0, timeout=8000)
    button("充值/调账", row).tap()
    field = p.locator("#adjAmount_input")
    modal.locator(".ant-radio-wrapper").filter(has_text="USD").tap()
    expect(p.locator("#adjPreview")).to_contain_text("¥720.00")
    capture(p, out, "usd")
    modal.locator(".ant-radio-wrapper").filter(has_text="CNY").tap()
    expect(p.locator("#adjPreview")).to_contain_text("¥100.00")
    field.fill("1000000000")
    field.press("Tab")
    expect(modal.get_by_text("金额超出可用范围")).to_be_visible()
    expect(button("确认入账", modal)).to_be_disabled()
    capture(p, out, "range")
    field.fill("100")
    field.press("Tab")
    p.locator("#adjReference").fill("qa-ref")
    p.locator("#adjNote").fill("test")
    ok = button("确认入账", modal)
    ok.scroll_into_view_if_needed()
    capture(p, out, "credit")
    db = sqlite3.connect(root / "test.db")
    db.execute("BEGIN IMMEDIATE")
    try:
        ok.evaluate("el=>{el.click();el.click();el.click()}")
        p.wait_for_timeout(550)
        expect(button("入账中", modal)).to_be_visible()
        capture(p, out, "pending")
    finally:
        db.rollback()
    expect(modal).not_to_be_visible(timeout=10000)
    p.wait_for_timeout(1450)
    # Despite the three clicks only one ledger entry should commit.
    capture(p, out, "success")
    assert (
        db.execute(
            "SELECT Balance FROM Users WHERE Email='qa-user@example.com'"
        ).fetchone()[0]
        == 1000000000000
    )
    assert (
        db.execute(
            "SELECT count(*) FROM CreditLedger WHERE Reference='qa-ref'"
        ).fetchone()[0]
        == 1
    )
    db.close()
    assert not errors, errors
    p.close()


def sync_checks(browser, root):
    """Use separate profiles to check log tab sync and cleanup."""
    out = root / "tabs"
    out.mkdir()
    contexts = [browser.new_context(locale="zh-CN") for _ in range(2)]
    errors = []
    try:
        tabs = []
        for i in (0, 0, 1, 0):
            p = contexts[i].new_page()
            p.on("pageerror", lambda e: errors.append(str(e)))
            p.goto(base + "/logs")
            expect(p.locator(".page:not([inert])")).to_be_visible()
            p.wait_for_function("!!localStorage.getItem('eg-log-tab-group')")
            tabs.append(p)
        switches = [p.locator(".ant-switch:visible").first for p in tabs]

        def check(value):
            for idx, switch in enumerate(switches):
                expect(switch).to_have_attribute(
                    "aria-checked", "true" if idx == 2 or value else "false"
                )

        info = contexts[0].new_page()
        info.on("pageerror", lambda e: errors.append(str(e)))
        info.goto(base + "/realtime")
        expect(info.locator(".page:not([inert])")).to_be_visible()
        expect(info.get_by_text("浏览器 2", exact=True)).to_be_visible()
        check(True)
        switches[1].click()
        check(False)
        capture(tabs[0], out, "same")
        capture(tabs[2], out, "other")
        capture(info, out, "monitor")
        switches[3].click()
        check(True)
        switches[0].click()
        check(False)
        capture(tabs[1], out, "peer")
        for p in tabs[:2]:
            p.locator('#app-menu a[href="users"]').click()
            expect(p.locator("article h1")).to_have_text("用户与计费")
        info.locator(".eg-pagehead button").first.click()
        counts = info.locator(".ant-table-row").filter(has_text="浏览器")
        expect(counts).to_have_count(2)
        for idx in range(2):
            expect(counts.nth(idx).locator("td").last).to_have_text("1")
        capture(info, out, "after")
        assert not errors, errors
    finally:
        for ctx in contexts:
            ctx.close()


def main():
    parser = argparse.ArgumentParser(
        description="Exercise YuSwitch with an isolated SQLite database and local mock provider."
    )
    parser.add_argument(
        "--exe",
        type=Path,
        help="Standalone release executable to copy into an empty directory",
    )
    parser.add_argument(
        "--engine", choices=["chromium", "firefox", "webkit"], default="chromium"
    )
    parser.add_argument("--navigation-only", action="store_true")
    args = parser.parse_args()
    if not __debug__:
        parser.error("Browser assertions require Python without -O")
    # The system HTTP proxy can strip WebSocket upgrade headers on loopback.
    for key in (
        "HTTP_PROXY",
        "HTTPS_PROXY",
        "http_proxy",
        "https_proxy",
        "ALL_PROXY",
        "all_proxy",
    ):
        os.environ.pop(key, None)
    os.environ["NO_PROXY"] = "127.0.0.1,localhost,::1"
    parent = repo / ".cachetest" / "browser"
    parent.mkdir(parents=True, exist_ok=True)
    root = Path(tempfile.mkdtemp(prefix=args.engine + "-", dir=parent))
    print(root, flush=True)
    exe = shutil.copy2(args.exe, root) if args.exe else None
    with run(root, args.engine, exe) as b:
        check_navigation(b, root)
        if args.navigation_only:
            return
        sync_checks(b, root)
        with ThreadingHTTPServer(("127.0.0.1", 0), Upstream) as server:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            try:
                failures = workflows(b, root / "flows", server)
                if failures:
                    raise RuntimeError(failures)
                for name in ("desktop", "mobile", "dark"):
                    mobile = name == "mobile"
                    scan(b, root, name, mobile, "dark" if name == "dark" else "light")
                    portal_views(b, root, name, mobile, name == "dark")
                history_checks(b, root, server)
                adjustment_checks(b, root)
                check_isolation(b)
            finally:
                server.shutdown()


if __name__ == "__main__":
    main()
