"""Exercise the embedded admin UI against an isolated loopback-only Release build."""
import json
import os
from pathlib import Path
import secrets
import socket
import subprocess
import tempfile
import time
from urllib.error import HTTPError
from urllib.request import urlopen, Request

from playwright.sync_api import sync_playwright, expect


def ports():
    with socket.socket() as first, socket.socket() as second:
        first.bind(("127.0.0.1", 0))
        second.bind(("127.0.0.1", 0))
        return first.getsockname()[1], second.getsockname()[1]


def check_busy_port(page, public):
    with socket.socket() as occupied:
        occupied.bind(("127.0.0.1", 0))
        occupied.listen()
        other = occupied.getsockname()[1]
        ports = page.locator("section").filter(has=page.get_by_role("heading", name="Ports", exact=True))
        http = ports.get_by_label("HTTP port", exact=True)
        save = ports.get_by_role("button", name="Save")
        http.fill(str(other))
        save.click()
        expect(ports).to_contain_text(f"Configured {other} · Active {public}")
        http.fill(str(public))
        save.click()
        expect(ports).to_contain_text(f"Configured {public} · Active {public}")


def check_shared_rule(page, settings):
    page.get_by_role("link", name="Sites", exact=True).click()
    page.get_by_role("button", name="Edit Intranet").click()
    page.get_by_label("Address of the server").fill("http://127.0.0.1:2")
    save = page.get_by_role("button", name="Save", exact=True)
    save.click()
    warning = page.get_by_role("dialog", name="Update access rules?")
    expect(warning).to_contain_text('The block rule "Shared" no longer covers Intranet on http://127.0.0.1:1')
    warning.get_by_role("button", name="Cancel").click()
    expect(warning).to_have_count(0)
    assert json.loads(settings.read_text(encoding="utf-8"))["sites"][0]["servers"][0]["address"].endswith(":1")
    save.click()
    warning.get_by_role("button", name="Save changes").click()
    expect(page.get_by_role("dialog")).to_have_count(0)
    page.reload()
    expect(page.get_by_text("http://127.0.0.1:2", exact=True)).to_be_visible()
    saved = json.loads(settings.read_text(encoding="utf-8"))
    assert saved["rules"][1]["servers"] == ["http://127.0.0.1:1"]


def check_dashboard(page):
    # One keystroke after sign-in marks one poll. No intervening clicks or form changes.
    def live(request):
        return "/api/live?" in request.url

    with page.expect_request(lambda request: live(request) and request.headers.get("x-hyproxy-activity") == "1"):
        page.keyboard.press("Tab")
    idle = page.wait_for_event("request", predicate=live)
    assert "x-hyproxy-activity" not in idle.headers


def exercise(folder):
    exe = Path(__file__).resolve().parents[2] / "src/ReverseProxy/bin/Release/net10.0/ReverseProxy.dll"
    command = ["dotnet", str(exe), "--data", str(folder)]
    environment = {k: v for k, v in os.environ.items() if not k.upper().startswith("HYPROXY_SYNC_")}
    password = secrets.token_urlsafe(24)
    subprocess.run([command[0], command[1], "set-password", *command[2:]], input=(password + "\n").encode(), env=environment, check=True)
    public, admin = ports()
    config = {
        "listen": {"address": "127.0.0.1", "httpPort": public, "httpsPort": None, "adminPort": admin},
        "sites": [{"name": name, "hosts": [name.lower() + ".example"], "servers": [{"address": "http://127.0.0.1:1"}],
                   "healthCheck": {"enabled": False}} for name in ("Intranet", "Other")],
        "rules": [{"name": "Office only", "action": "block", "sites": ["intranet"]},
                  {"name": "Shared", "action": "block", "sites": ["Intranet", "Other"], "servers": ["http://127.0.0.1:1"]}],
    }
    config["sites"][0]["acceptAnyCertificate"] = True
    settings = folder / "config.json"
    settings.write_text(json.dumps(config), encoding="utf-8")
    process = subprocess.Popen(command, env=environment)
    url = f"http://127.0.0.1:{admin}/"
    try:
        for _ in range(100):
            if process.poll() is not None:
                raise RuntimeError("The service exited during startup")
            try:
                with urlopen(url + "api/hello", timeout=0.3) as result:
                    if json.load(result)["passwordSet"]:
                        break
            except OSError:
                time.sleep(0.1)
        else:
            raise TimeoutError("Admin listener did not start")

        with sync_playwright() as playwright:
            browser = playwright.chromium.launch(channel="msedge")
            page = browser.new_page()
            page.set_default_timeout(10000)
            errors = []
            page.on("pageerror", lambda error: errors.append(str(error)))
            page.goto(url)
            page.get_by_label("Password", exact=True).fill(password)
            page.get_by_role("button", name="Sign in").click()
            legacy_warning = page.get_by_text("Intranet still has acceptAnyCertificate", exact=False)
            expect(legacy_warning).to_be_visible()
            check_dashboard(page)
            page.get_by_label("Chart period").select_option("day")
            expect(page.get_by_role("img", name="Requests per 900 seconds", exact=False)).to_be_visible()
            page.get_by_role("link", name="Sites", exact=True).click()
            page.get_by_role("button", name="Edit Intranet").click()
            page.get_by_text("More settings", exact=True).click()
            expect(page.get_by_role("checkbox", name="Accept any certificate", exact=False)).to_have_count(0)
            expect(page.get_by_role("dialog")).to_contain_text("valid certificate trusted by this computer")
            page.get_by_label("Requests per minute per client IP").fill("60")
            page.get_by_label("Set response headers").fill("X-Office: test")
            page.get_by_label("Set request headers").fill("X-Region: East\nx-region: West")
            test = page.get_by_role("button", name="Test", exact=True)
            test.click()
            expect(page.get_by_role("dialog")).to_contain_text("is repeated")
            page.get_by_label("Set request headers").fill("X-Region: East")
            page.get_by_label("Page to check").fill("/status")
            page.get_by_label("Only a success").check()
            with page.expect_request("**/api/test-server") as probe:
                test.click()
            assert probe.value.post_data_json == {
                "address": "http://127.0.0.1:1", "hosts": ["intranet.example"], "sendOriginalHost": True,
                "path": "/status", "requireSuccess": True, "requestHeaders": {"X-Region": "East"},
            }
            page.get_by_role("button", name="Save", exact=True).click()
            expect(page.get_by_role("dialog")).to_have_count(0)
            page.reload()
            expect(page.get_by_text("60 requests per minute", exact=False)).to_be_visible()
            expect(legacy_warning).to_have_count(0)
            saved = json.loads(settings.read_text(encoding="utf-8"))
            assert saved["sites"][0]["acceptAnyCertificate"] is False
            assert saved["rules"][0]["sites"] == ["Intranet"]
            assert saved["sites"][0]["responseHeaders"] == {"X-Office": "test"}
            try:
                urlopen(Request(f"http://127.0.0.1:{public}/", headers={"Host": "intranet.example"}), timeout=5)
            except HTTPError as failure:
                assert failure.code == 403
            else:
                raise AssertionError("Request should have been blocked")

            page.locator("nav").get_by_text("Accounts").click()
            expect(page.get_by_text("Audit history", exact=True)).to_be_visible()
            page.locator("nav").get_by_text("Settings").click()
            logging = page.get_by_label("Write every request to a file")
            queries = page.get_by_label("Include query parameter names in CSV files")
            logging.uncheck()
            expect(queries).to_be_disabled()
            logging.check()
            expect(queries).to_be_enabled()
            with page.expect_download() as download:
                page.get_by_role("button", name="Export JSON").click()
            data = json.loads(download.value.path().read_text(encoding="utf-8"))
            assert data == saved
            page.get_by_role("button", name="Show backups").click()
            page.get_by_role("button", name="Restore", exact=True).first.click()
            with page.expect_event("load"):
                page.get_by_role("button", name="Replace settings").click()
            expect(page.get_by_role("button", name="Import JSON")).to_be_visible()
            assert json.loads(settings.read_text(encoding="utf-8"))["sites"][0]["requestsPerMinute"] == 0
            page.get_by_label("Configuration file").set_input_files(download.value.path())
            page.get_by_role("button", name="Import JSON").click()
            with page.expect_event("load"):
                page.get_by_role("button", name="Replace settings").click()
            assert json.loads(settings.read_text(encoding="utf-8")) == saved
            check_busy_port(page, public)
            check_shared_rule(page, settings)
            page.get_by_role("button", name="Sign out").click()
            page.get_by_label("Password", exact=True).fill(password)
            page.get_by_role("button", name="Sign in").click()
            expect(page.get_by_role("button", name="Edit Intranet")).to_be_visible()
            assert not errors, errors
            browser.close()
    finally:
        process.terminate()
        process.wait(timeout=10)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="hyproxy-ui-") as directory:
        exercise(Path(directory))
    print("Admin browser smoke test passed.")
