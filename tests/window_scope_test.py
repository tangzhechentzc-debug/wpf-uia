#!/usr/bin/env python3
"""Verify window pinning and popup scope through a disposable WPF Fixture."""

import argparse
import ctypes
from ctypes import wintypes
import hashlib
import json
from pathlib import Path
import subprocess
import sys

sys.dont_write_bytecode = True
from keyboard_diagnostics_test import remaining_identities, save_evidence_screenshot, smoke, tool_payload, wait_for


MAIN_TITLE = "UIA scope fixture main"
SECOND_TITLE = "UIA scope fixture second"
MODAL_TITLE = "UIA scope fixture modal"
FOREIGN_TITLE = "UIA scope fixture foreign"
POPUP = "Scope.PopupChoice"


class NativeWindows:
    def __init__(self):
        self.user = ctypes.WinDLL("user32", use_last_error=True)
        self.callback = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
        self.user.EnumWindows.argtypes = [self.callback, wintypes.LPARAM]
        self.user.GetWindowTextW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
        self.user.GetClassNameW.argtypes = [wintypes.HWND, wintypes.LPWSTR, ctypes.c_int]
        self.user.GetWindowLongW.argtypes = [wintypes.HWND, ctypes.c_int]
        self.user.GetWindowThreadProcessId.argtypes = [wintypes.HWND, ctypes.POINTER(wintypes.DWORD)]
        self.user.IsWindow.argtypes = [wintypes.HWND]
        self.user.IsWindowEnabled.argtypes = [wintypes.HWND]
        self.user.IsWindowVisible.argtypes = [wintypes.HWND]
        self.user.GetWindow.argtypes = [wintypes.HWND, wintypes.UINT]
        self.user.GetWindow.restype = wintypes.HWND

    def info(self, handle):
        pid = wintypes.DWORD()
        thread = self.user.GetWindowThreadProcessId(handle, ctypes.byref(pid))
        class_name = ctypes.create_unicode_buffer(300)
        self.user.GetClassNameW(handle, class_name, len(class_name))
        return {"handle": handle, "pid": pid.value if thread else None,
                "owner": self.user.GetWindow(handle, 4), "visible": bool(self.user.IsWindowVisible(handle)),
                "enabled": bool(self.user.IsWindowEnabled(handle)), "className": class_name.value,
                "style": self.user.GetWindowLongW(handle, -16) & 0xffffffff,
                "extendedStyle": self.user.GetWindowLongW(handle, -20) & 0xffffffff}

    def find(self, pid, title):
        handles = []

        @self.callback
        def collect(handle, _):
            if self.info(handle)["pid"] == pid and self.user.IsWindowVisible(handle):
                current = ctypes.create_unicode_buffer(300)
                self.user.GetWindowTextW(handle, current, len(current))
                if current.value == title:
                    handles.append(handle)
            return True

        self.user.EnumWindows(collect, 0)
        if len(handles) > 1:
            raise AssertionError("Ambiguous exact native window")
        return handles[0] if handles else None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", required=True, type=Path)
    parser.add_argument("--fixture", required=True, type=Path)
    parser.add_argument("--other-fixture", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    options = parser.parse_args()
    server, fixture, other = (path.resolve(strict=True) for path in
                              (options.server, options.fixture, options.other_fixture))
    if fixture == other or fixture.name != other.name:
        parser.error("The two Fixture executables must have the same filename at different paths")
    output = options.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    server_path, fixture_path, other_path = map(smoke.normalize_path, (server, fixture, other))
    before = smoke.windows_processes()
    if any(record["path"] in (fixture_path, other_path) for record in before.values()):
        parser.error("An executable path is already in use by a Fixture process")

    native = NativeWindows()
    report = {"status": "FAIL", "assertions": [], "captures": {}, "screenshots": {}, "cleanup": [],
              "versions": {str(path): hashlib.sha256(path.read_bytes()).hexdigest()
                           for exe in (server, fixture, other) for path in (exe, exe.with_suffix(".dll"))}}
    owned = {}
    client = foreign = None

    def check(name, condition, details=None):
        report["assertions"].append({"name": name, "status": "PASS" if condition else "FAIL", "details": details})
        if not condition:
            raise AssertionError(f"{name}: {details}")

    def call(tool, **arguments):
        response = tool_payload(client, tool, **arguments)
        if response["ok"] is not True:
            raise AssertionError(f"{tool}: {response}")
        return response["result"]

    def reject(label, tool, reason=None, **arguments):
        response = tool_payload(client, tool, **arguments)
        report["captures"][label] = response
        check(label, response["ok"] is False and (reason is None or response.get("reason") == reason), response)
        return response

    def state(window, element, **options):
        return call("get_element_state", windowHandle=window, automationId=element, **options)

    def value(window, element="Scope.Counter"):
        return state(window, element)["element"]["Value"]

    def wait_value(window, element, expected):
        wait_for(lambda: value(window, element) == expected, f"{element} did not reach {expected!r}")

    def click(window, element, **options):
        return call("click_element", windowHandle=window, automationId=element, **options)

    def save_image(name, handle):
        report["screenshots"][name] = save_evidence_screenshot(handle, output / (name + ".bmp"))

    def capture_owned():
        snapshot = smoke.windows_processes()
        descendants = {client.process.pid}
        while True:
            more = {pid for pid, record in snapshot.items() if record["parent"] in descendants}
            if more.issubset(descendants):
                break
            descendants |= more
        for pid, record in snapshot.items():
            identity = (pid, record["created"])
            if not record["created"] or before.get(pid, {}).get("created") == record["created"]:
                continue
            if (record["path"] in (server_path, fixture_path) and pid != client.process.pid
                    and (pid in descendants or identity in client.descendant_identities)
                    or foreign is not None and pid == foreign.pid and record["path"] == other_path):
                owned[identity] = record
        return snapshot

    try:
        client = smoke.StdioClient(server, output)
        initialized = client.request("initialize", {"protocolVersion": "2024-11-05", "capabilities": {},
                                     "clientInfo": {"name": "window-scope-fixture", "version": "1.0"}})
        check("MCP initializes", "result" in initialized)
        client.notify("notifications/initialized")
        response = client.request("tools/list")
        schemas = {entry["name"]: entry["inputSchema"].get("properties", {}) for entry in response["result"]["tools"]}
        check("Existing tool names and additive inputs available", {"launch_or_attach", "get_ui_tree", "click_element",
              "set_text", "wait_for_element", "get_element_state", "wait_for_window"}.issubset(schemas)
              and all("windowHandle" in schemas[name] for name in ("get_ui_tree", "click_element", "set_text",
                       "wait_for_element", "get_element_state"))
              and {"view", "automationId", "includeOwnedPopups"}.issubset(schemas["get_ui_tree"])
              and {"action", "includeOwnedPopups"}.issubset(schemas["click_element"]), sorted(schemas))
        launch = call("launch_or_attach", exePath=str(fixture), args="--window-fixture")
        pid, main_window = launch["processId"], launch["window"]["handle"]
        report["captures"]["launch"] = launch
        check("Private Fixture PID, HWND and executable match", launch["startedByServer"]
              and launch["window"]["automationId"] == "Scope.Main" and native.info(main_window)["pid"] == pid
              and capture_owned()[pid]["path"] == fixture_path)
        auto = call("get_ui_tree")
        check("Unpinned root still returns the original main window", auto["window"]["handle"] == main_window)

        click(main_window, "Scope.OpenSecond")
        second = call("wait_for_window", title=SECOND_TITLE, timeoutMs=2500)["window"]["handle"]
        call("wait_for_element", windowHandle=second, automationId="Scope.Counter", timeoutMs=2000)
        check("Distinct HWNDs resolve duplicated IDs to independent controls",
              value(main_window) == "Main:0" and value(second) == "Second:0" and main_window != second
              and native.info(second)["pid"] == pid)
        click(main_window, "Scope.Commit")
        wait_value(main_window, "Scope.Counter", "Main:1")
        check("Legacy auto pattern Invoke in pinned main cannot mutate other HWND", value(second) == "Second:0")
        call("set_text", windowHandle=main_window, automationId="Scope.Editor", text="Main:written")
        check("Pinned set_text changes its actual editor without changing a same-ID sibling",
              value(main_window, "Scope.Editor") == "Main:written"
              and value(second, "Scope.Editor") == "Second:initial")

        first_expand = click(main_window, "Scope.DropDown", action="Expand")
        wait_value(main_window, "Scope.ExpansionCount", "1")
        repeated_expand = click(main_window, "Scope.DropDown", action="Expand")
        report["captures"]["expanded"] = first_expand
        report["captures"]["repeatedExpand"] = repeated_expand
        check("Explicit Expand chooses ExpandCollapse and is idempotent", first_expand["actionCompleted"]
              and first_expand["action"] == repeated_expand["action"] == "Expand"
              and first_expand["pattern"] == repeated_expand["pattern"] == "ExpandCollapse"
              and first_expand["expandCollapseState"] == repeated_expand["expandCollapseState"] == "Expanded"
              and value(main_window, "Scope.ExpansionCount") == "1"
              and value(main_window, "Scope.DefaultInvokeCount") == "0", [first_expand, repeated_expand])
        main_popup = int(value(main_window, "Scope.PopupHandle"))
        popup_info = native.info(main_popup)
        report["captures"]["nativeMainPopup"] = popup_info
        check("Independent Window Fixture opened a separate HWND in its process", main_popup != main_window
              and popup_info["pid"] == pid and popup_info["visible"] and popup_info["owner"] == main_window
              and popup_info["style"] & 0x80000000 and not popup_info["style"] & 0x00C00000, popup_info)
        outside = reject("Raw descendant in a separate popup HWND is outside strict pin",
                         "get_element_state", "element_not_found", windowHandle=main_window, automationId=POPUP)
        check("No popup search ran and native scope filtering excluded the projected descendant",
              outside["scope"]["outsideWindowCount"] > 0 and outside["scope"]["popupSearch"] is None)
        reject("Unrequested popup action cannot execute", "click_element", "element_not_found",
               windowHandle=main_window, automationId=POPUP, action="Invoke")
        check("Blocked popup action caused no commit", value(main_window) == "Main:1")
        reject("A related popup cannot be searched without an explicit parent HWND", "get_element_state",
               automationId=POPUP, includeOwnedPopups=True)
        popup = state(main_window, POPUP, includeOwnedPopups=True)
        report["captures"]["popupState"] = popup
        check("Opt-in returns the expected action and separately identifies primary and searched popup HWNDs",
              popup["element"]["Name"] == "Choose Main popup item" and popup["scope"]["root"]["handle"] == main_window
              and popup["scope"]["matchedRoot"]["handle"] == main_popup
              and any(candidate["status"] == "searched" and candidate["window"]["handle"] == main_popup
                      for candidate in popup["scope"]["consideredPopups"]), popup)
        popup_tree = call("get_ui_tree", windowHandle=main_window, automationId=POPUP,
                          name="Choose Main popup item", controlType="Button",
                          includeOwnedPopups=True, view="Raw", interactiveOnly=False)
        report["captures"]["popupSubtree"] = popup_tree
        check("Raw subtree after exact ID/name/type locators includes the named popup action",
              popup_tree["scope"]["view"] == "Raw"
              and any(node["AutomationId"] == POPUP and node["ControlType"] == "Button" for node in popup_tree["nodes"]), popup_tree)
        reject("Raw subtree locator requires the supplied exact name as well as ID", "get_ui_tree",
               "element_not_found", windowHandle=main_window, automationId=POPUP, name="Incorrect fixture item",
               includeOwnedPopups=True, view="Raw", interactiveOnly=False)
        save_image("fixture-popup", main_popup)
        click(main_window, POPUP, action="Invoke", includeOwnedPopups=True)
        wait_value(main_window, "Scope.Counter", "Main:2")

        click(second, "Scope.DropDown", action="Expand")
        wait_value(second, "Scope.ExpansionCount", "1")
        second_popup = int(value(second, "Scope.PopupHandle"))
        report["captures"]["nativeOtherWindowPopup"] = native.info(second_popup)
        check("Matching IDs from second same-PID popup are resolved only in its own scope",
              main_popup != second_popup and state(second, POPUP, includeOwnedPopups=True)["element"]["Name"] == "Choose Second popup item")
        click(second, POPUP, action="Invoke", includeOwnedPopups=True)
        wait_value(second, "Scope.Counter", "Second:1")
        check("Popup selections did not bleed across pinned HWNDs", value(main_window) == "Main:2")
        collapse = click(second, "Scope.DropDown", action="Collapse")
        wait_value(second, "Scope.PopupHandle", "")
        check("Explicit Collapse reports Collapsed", collapse["expandCollapseState"] == "Collapsed", collapse)
        reject("Closed popup target is absent with opt-in", "get_element_state",
               windowHandle=second, automationId=POPUP, includeOwnedPopups=True)
        click(main_window, "Scope.DropDown", action="Collapse")
        wait_value(main_window, "Scope.PopupHandle", "")

        click(second, "Scope.CloseSecond", action="Invoke")
        wait_for(lambda: not native.user.IsWindow(second), "Second window was not destroyed")
        reject("Closed previously verified HWND is rejected", "get_ui_tree", "invalid_window_handle", windowHandle=second)

        click(main_window, "Scope.OpenModal", action="Invoke")
        modal = call("wait_for_window", title=MODAL_TITLE, timeoutMs=2500)["window"]["handle"]
        call("wait_for_element", windowHandle=modal, automationId="Scope.CloseModal", timeoutMs=2000)
        evidence = native.info(modal)
        report["captures"]["nativeModal"] = evidence
        check("Modal HWND ownership and disabled main window independently confirmed",
              evidence["owner"] == main_window and not native.info(main_window)["enabled"], evidence)
        auto = call("get_ui_tree")
        check("Legacy unpinned UIA still follows the current modal", auto["window"]["handle"] == modal, auto["window"])
        blocked = reject("Pinned main action is blocked while its modal is present", "click_element",
                         "window_blocked_by_modal", windowHandle=main_window, automationId="Scope.Commit", action="Invoke")
        check("Blocked action response preserves requested and resolved main HWND",
              blocked["scope"]["requestedWindowHandle"] == main_window
              and blocked["scope"]["root"]["handle"] == main_window)
        reject("Activation is blocked by the owned modal", "activate_window", "window_blocked_by_modal",
               windowHandle=main_window)
        blocked_enter = reject("Pinned Enter write is blocked before dispatch into disabled main", "set_text",
                               "window_blocked_by_modal", windowHandle=main_window,
                               automationId="Scope.Editor", text="Blocked test text", pressEnter=True)
        check("Blocked keyboard mutation reports no write and no send",
              blocked_enter["keyboard"]["textWriteStatus"] == "not_started"
              and blocked_enter["keyboard"]["sendStatus"] == "not_sent", blocked_enter["keyboard"])
        save_image("fixture-modal", modal)
        click(modal, "Scope.CloseModal", action="Invoke")
        wait_for(lambda: not native.user.IsWindow(modal), "Modal was not destroyed")
        check("Blocked main action caused no commit and automatic scope returned to main",
              value(main_window) == "Main:2" and value(main_window, "Scope.Editor") == "Main:written"
              and call("get_ui_tree")["window"]["handle"] == main_window)

        click(main_window, "Scope.OpenDecorations", action="Invoke")
        shadow = wait_for(lambda: value(main_window, "Scope.ShadowHandle"), "Shadow HWND was not published")
        tooltip = wait_for(lambda: value(main_window, "Scope.ToolTipHandle"), "ToolTip HWND was not published")
        shadow, tooltip = int(shadow), int(tooltip)
        shadow_info, tooltip_info = native.info(shadow), native.info(tooltip)
        report["captures"]["nativeDecorations"] = [shadow_info, tooltip_info]
        check("Separate owned shadow and programmatic tooltip have visible test-owned HWNDs",
              shadow != tooltip and shadow_info["owner"] == main_window and shadow_info["pid"] == pid
              and tooltip_info["pid"] == pid and shadow_info["visible"] and tooltip_info["visible"])
        rejected_shadow = reject("Explicit shadow HWND is rejected by its UIA name", "get_ui_tree",
                                 "window_is_decoration", windowHandle=shadow)
        check("Shadow's native title does not match its recognized UIA name",
              rejected_shadow["scope"]["root"]["title"] == "Scope Fixture Shadow")
        reject("Explicit tooltip HWND is rejected", "get_ui_tree", "window_is_decoration", windowHandle=tooltip)
        check("Pinned and legacy automatic UIA scopes retain the primary while decorations are visible",
              value(main_window) == "Main:2" and call("get_ui_tree")["window"]["handle"] == main_window
              and native.info(shadow)["visible"] and native.info(tooltip)["visible"])
        save_image("fixture-shadow", shadow)
        save_image("fixture-tooltip", tooltip)
        click(main_window, "Scope.CloseDecorations", action="Invoke")
        wait_for(lambda: not native.user.IsWindowVisible(shadow) and not native.user.IsWindowVisible(tooltip),
                 "Fixture decorations did not close")

        foreign = subprocess.Popen([str(other), "--window-fixture-foreign"], creationflags=subprocess.CREATE_NO_WINDOW)
        other_window = wait_for(lambda: native.find(foreign.pid, FOREIGN_TITLE), "Same-name Fixture did not open")
        report["captures"]["nativeForeign"] = native.info(other_window)
        snapshot = capture_owned()
        check("Same-name sibling executable has distinct path and verified PID",
              foreign.pid != pid and snapshot[foreign.pid]["path"] == other_path and
              (foreign.pid, snapshot[foreign.pid]["created"]) in owned)
        reject("Live HWND from another PID is rejected", "get_element_state", "window_pid_mismatch",
               windowHandle=other_window, automationId="Scope.Counter")
        reject("Activation refuses a live HWND from another process", "activate_window", "window_pid_mismatch",
               windowHandle=other_window)
        ambiguous = reject("Same-name process-only attachment is rejected", "launch_or_attach", processName=fixture.name)
        check("Duplicate process-name error identifies ambiguity", "ambiguous" in ambiguous.get("error", "").casefold())
        exact = call("launch_or_attach", exePath=str(fixture), processName=fixture.name)
        check("Exact executable path disambiguates original process", exact["processId"] == pid
              and value(main_window) == "Main:2", exact)
        click(main_window, "Scope.OpenDocuments")
        source_scope = {"automationId": "Scope.Document", "name": "Source project", "controlType": "Group"}
        test_scope = {"automationId": "Scope.Document", "name": "Test project", "controlType": "Group"}
        call("wait_for_element", windowHandle=main_window, automationId="Scope.NewUnit", within=test_scope)
        reject("Same-HWND document duplicates remain ambiguous without scope", "click_element", "ambiguous_locator",
               windowHandle=main_window, automationId="Scope.NewUnit")
        reject("Ambiguous container is refused without invoking either duplicate", "click_element", "ambiguous_ancestor",
               windowHandle=main_window, automationId="Scope.NewUnit", within={"automationId": "Scope.Document"})
        reject("Missing container cannot fall back to the window", "get_element_state", "ancestor_not_found",
               windowHandle=main_window, automationId="Scope.NewUnit", within={"name": "Missing project"})
        reject("Document scope requires explicit HWND", "click_element", automationId="Scope.NewUnit", within=test_scope)
        reject("Document scope cannot escape into owned popups", "click_element",
               windowHandle=main_window, automationId="Scope.NewUnit", within=test_scope, includeOwnedPopups=True)
        scoped = click(main_window, "Scope.NewUnit", within=test_scope, action="Invoke")
        check("Same-HWND invoke mutates only the selected document",
              scoped["scope"]["withinElement"]["Name"] == "Test project"
              and scoped["scope"]["withinCandidateCount"] == 1
              and state(main_window, "Scope.DocumentCounter", within=source_scope)["element"]["Value"] == "Source project:initial"
              and state(main_window, "Scope.DocumentCounter", within=test_scope)["element"]["Value"] == "Test project:created",
              scoped)
        call("set_text", windowHandle=main_window, automationId="Scope.DocumentCounter",
             within=test_scope, text="Test project:written", pressEnter=False)
        check("Scoped write does not affect the other document",
              state(main_window, "Scope.DocumentCounter", within=source_scope)["element"]["Value"] == "Source project:initial"
              and state(main_window, "Scope.DocumentCounter", within=test_scope)["element"]["Value"] == "Test project:written")
        report["status"] = "PASS"
    except Exception as error:
        report["failure"] = str(error)
    finally:
        if client:
            try:
                snapshot = capture_owned()
                for (pid, created), record in owned.items():
                    if record["path"] in (fixture_path, other_path) and snapshot.get(pid, {}).get("created") == created:
                        report["cleanup"].append(smoke.terminate_verified_process(record))
                if foreign is not None:
                    foreign.wait(timeout=5)
                    foreign = None
                client.close()
                report["cleanup"].append({"process": "mcp_server", "exitCode": client.process.returncode})
                for identity in remaining_identities(owned):
                    try:
                        report["cleanup"].append(smoke.terminate_verified_process(owned[identity]))
                    except PermissionError:
                        if remaining_identities([identity]):
                            raise
                        report["cleanup"].append({"pid": identity[0], "status": "exited_during_cleanup"})
                report["cleanupVerified"] = not remaining_identities(owned)
                if not report["cleanupVerified"]:
                    report["status"] = "FAIL"
            except Exception as error:
                report["cleanup"].append({"error": str(error)})
                report["status"] = "FAIL"
                if client.process.poll() is None:
                    client.close()
            report["processIdentities"] = list(owned.values())
            (output / "protocol.json").write_text(json.dumps(client.events, indent=2), encoding="utf-8")
        (output / "report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(json.dumps({"status": report["status"], "failure": report.get("failure"),
                      "assertions": len(report["assertions"]), "report": str(output / "report.json")}))
    return 0 if report["status"] == "PASS" else 1


if __name__ == "__main__":
    sys.exit(main())
