#!/usr/bin/env python3
"""Test semantic grid-cell operations with disposable WPF controls and actual input."""

import argparse
import ctypes
from ctypes import wintypes
import hashlib
import json
from pathlib import Path
import subprocess
import sys

sys.dont_write_bytecode = True
from keyboard_diagnostics_test import foreground, remaining_identities, save_evidence_screenshot, smoke, tool_payload, wait_for


KEY = "1.1.1"
NAME = "建筑外立面改造"
SIBLING = "1.1.2"
SIBLING_NAME = "建筑幕墙改造"
PRICE = "控制价(元)"
PERCENT = "目标比例(%)"
TOTAL = "目标合计(元)"
PROJECT = "工程名称"
FORMULA_ROW = "FORM-01"
FORMULA_COLUMN = "计算基础"
FORMULA_BEFORE = "ROUND((A123456789+B123456789+C123456789+D123456789)*1.06,2)+A123456789+B123456789"
FORMULA_AFTER = FORMULA_BEFORE + "+12"
FORMULA_LEFT = "计算类别"
FORMULA_RATE = "费率(%)"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--server", required=True, type=Path)
    parser.add_argument("--fixture", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--activation-gate", action="store_true",
                        help="Wait for a window activator to confirm it has finished before sending input")
    parser.add_argument("--formula-only", action="store_true",
                        help="Run just the oversized formula and adjacent-cell checks")
    parser.add_argument("--toggle-only", action="store_true",
                        help="Run the scoped unnamed-checkbox checks without pointer input")
    parser.add_argument("--hit-probe", type=Path,
                        help="Record pre-edit native and UIA hits with a read-only probe executable")
    options = parser.parse_args()
    server, fixture = (path.resolve(strict=True) for path in (options.server, options.fixture))
    output = options.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    server_path, fixture_path = map(smoke.normalize_path, (server, fixture))
    baseline = smoke.windows_processes()
    if any(record["path"] in (fixture_path, server_path) for record in baseline.values()):
        parser.error("Expected unused private Fixture and MCP executable paths")
    report = {"status": "FAIL", "assertions": [], "captures": {}, "screenshots": {}, "cleanup": [],
              "versions": {str(file): hashlib.sha256(file.read_bytes()).hexdigest() for exe in (server, fixture)
                           for file in (exe, exe.with_suffix(".dll"))}}
    client = None
    hwnd = None
    owned = {}

    def check(label, condition, detail=None):
        report["assertions"].append({"name": label, "status": "PASS" if condition else "FAIL", "detail": detail})
        if not condition:
            raise AssertionError(f"{label}: {detail}")

    def capture(label, value):
        report["captures"][label] = value
        return value

    def call(tool, **arguments):
        response = tool_payload(client, tool, **arguments)
        if response["ok"] is not True:
            raise AssertionError(f"{tool}: {response}")
        return response["result"]

    def grid(action, column, row=KEY, row_name=NAME, **arguments):
        if row_name is not None:
            arguments["rowName"] = row_name
        return tool_payload(client, "grid_cell", windowHandle=hwnd, rowKey=row,
                            column=column, action=action, **arguments)

    def grid_success(action, column, row=KEY, row_name=NAME, **arguments):
        response = grid(action, column, row, row_name, **arguments)
        if response["ok"] is not True:
            capture("unexpectedGridResponse", response)
            if response.get("reason") == "grid_pointer_mismatch":
                position = wintypes.POINT()
                if ctypes.WinDLL("user32", use_last_error=True).GetCursorPos(ctypes.byref(position)):
                    capture("cursorAfterRejectedPointerMove", {"x": position.x, "y": position.y})
            raise AssertionError(f"grid_cell {action}: {response}")
        return response["result"]

    def read(column, row=KEY, row_name=NAME):
        result = grid_success("Read", column, row, row_name)
        return result["text"]

    def state(automation_id):
        return call("get_element_state", windowHandle=hwnd, automationId=automation_id)["element"]["Value"]

    def display(automation_id):
        return tool_payload(client, "get_element_state", windowHandle=hwnd, automationId=automation_id)

    def checkbox(name):
        return call("get_element_state", windowHandle=hwnd, name=name, controlType="CheckBox")["toggleState"]

    def selection():
        return {"count": state("GridFixture.SelectionCount"), "target": checkbox(NAME), "sibling": checkbox(SIBLING_NAME)}

    def wait_selection(expected):
        def observe():
            try:
                result = selection()
            except AssertionError as error:
                if "'reason': 'element_not_found'" not in str(error):
                    raise
                return None
            return result if result == expected else None

        return wait_for(observe, f"Fixture checks did not reach {expected}")

    def save_image(label, handle):
        report["screenshots"][label] = save_evidence_screenshot(handle, output / (label + ".bmp"))

    def capture_owned():
        processes = smoke.windows_processes()
        children = {client.process.pid}
        while True:
            more = {pid for pid, item in processes.items() if item["parent"] in children}
            if more.issubset(children):
                break
            children |= more
        for pid, item in processes.items():
            identity = (pid, item["created"])
            if (item["created"] and item["path"] in (fixture_path, server_path) and pid != client.process.pid
                    and identity != (pid, baseline.get(pid, {}).get("created"))
                    and (pid in children or identity in client.descendant_identities)):
                owned[identity] = item
        return processes

    def verify_overflow(pid):
        call("click_element", windowHandle=hwnd, automationId="GridFixture.ShowFormulaRow", action="Invoke")
        call("wait_for_element", windowHandle=hwnd, automationId="GridFixture.FormulaValue", timeoutMs=2500)
        if options.hit_probe:
            probe = options.hit_probe.resolve(strict=True)
            target = output / "formula-native-uia-hits.json"
            with target.open("wb") as stdout, target.with_suffix(".stderr").open("wb") as stderr:
                inspected = subprocess.run([str(probe), str(hwnd), str(pid), str(fixture), FORMULA_ROW,
                                            FORMULA_LEFT, FORMULA_COLUMN, FORMULA_RATE], stdout=stdout,
                                           stderr=stderr, timeout=15, creationflags=subprocess.CREATE_NO_WINDOW)
            check("Independent native and UIA hit probe completed", inspected.returncode == 0, str(target))
            snapshot = json.loads(target.read_bytes())
            hits = {entry["header"]["name"]: entry["hits"][1] for entry in snapshot["intersections"]}
            capture("overflowFixtureHitCenters", hits)
            expected = {FORMULA_LEFT: "GridFixture.FormulaBasisType", FORMULA_COLUMN: "GridFixture.FormulaValue",
                        FORMULA_RATE: "GridFixture.FormulaRate"}
            check("Independent hit testing finds three exact Text controls in the owned foreground window",
                  snapshot["desktopForeground"] == hwnd and hits.keys() == expected.keys() and all(
                      evidence["nativeTop"] == hwnd and evidence.get("hit") and evidence["hit"]["id"] == expected[name]
                      for name, evidence in hits.items()), hits)
        left_before = grid_success("Read", FORMULA_LEFT, FORMULA_ROW, None)
        rate_before = grid_success("Read", FORMULA_RATE, FORMULA_ROW, None)
        formula_before = capture("overflowFormulaBefore", grid_success("Read", FORMULA_COLUMN, FORMULA_ROW, None))
        bounds = formula_before["cell"]["cellBounds"]
        header = formula_before["cell"]["headerBounds"]
        proof = formula_before["cell"]["overflowProof"]
        check("Exposed formula text is wider than its header, crosses the rate column, and still resolves to the anchored row",
              formula_before["text"] == FORMULA_BEFORE
              and bounds["Left"] + bounds["Width"] // 2 > header["Right"]
              and bounds["Right"] > rate_before["cell"]["cellBounds"]["Right"]
              and proof["leftHeader"] == FORMULA_LEFT and proof["rightHeader"] == FORMULA_RATE
              and left_before["text"] == "人工" and rate_before["text"] == "1.25", formula_before)
        save_image("scope-formula-overflow", hwnd)
        formula_edit = capture("overflowFormulaEdit", grid_success("Edit", FORMULA_COLUMN, FORMULA_ROW, None,
                                                                  value=FORMULA_AFTER))
        check("Only the exact wide formula editor was activated and committed; independent UIA reads preserve both neighbors",
              formula_edit["diagnostics"]["textWriteStatus"] == "written"
              and formula_edit["diagnostics"]["commitStatus"] == "read_back"
              and state("GridFixture.FormulaPointerDowns") == "2"
              and state("GridFixture.LastEditor") == FORMULA_ROW + "|" + FORMULA_COLUMN
              and state("GridFixture.LastCommit") == FORMULA_ROW + "|" + FORMULA_COLUMN + "|" + FORMULA_AFTER
              and state("GridFixture.LastCommitKey") == "Tab"
              and display("GridFixture.FormulaEditor").get("reason") == "element_not_found"
              and read(FORMULA_COLUMN, FORMULA_ROW, None) == FORMULA_AFTER
              and display("GridFixture.FormulaValue")["result"]["element"]["Name"] == FORMULA_AFTER
              and display("GridFixture.FormulaBasisType")["result"]["element"]["Name"] == "人工"
              and display("GridFixture.FormulaRate")["result"]["element"]["Name"] == "1.25", formula_edit)

        pointer_count = state("GridFixture.FormulaPointerDowns")
        last_formula_commit = state("GridFixture.LastCommit")
        call("click_element", windowHandle=hwnd, automationId="GridFixture.ToggleFormulaRate", action="Invoke")
        wait_for(lambda: display("GridFixture.FormulaRate").get("reason") == "element_not_found",
                 "Fixture right neighbor still exposed")
        missing_neighbor = capture("overflowWithoutRightNeighbor", grid("Edit", FORMULA_COLUMN, FORMULA_ROW, None,
                                                                       value=FORMULA_AFTER + "+99"))
        check("Missing adjacent cell proof blocks the ambiguous wide candidate without pointer activity or write",
              missing_neighbor["ok"] is False and missing_neighbor["reason"] == "grid_cell_not_unique"
              and missing_neighbor["grid"]["pointerStatus"] == "not_sent"
              and missing_neighbor["grid"]["textWriteStatus"] == "not_started"
              and missing_neighbor["grid"]["sendStatus"] == "not_sent"
              and state("GridFixture.FormulaPointerDowns") == pointer_count
              and display("GridFixture.FormulaEditor").get("reason") == "element_not_found"
              and state("GridFixture.LastCommit") == last_formula_commit
              and display("GridFixture.FormulaValue")["result"]["element"]["Name"] == FORMULA_AFTER, missing_neighbor)
        call("click_element", windowHandle=hwnd, automationId="GridFixture.ToggleFormulaRate", action="Invoke")
        call("wait_for_element", windowHandle=hwnd, automationId="GridFixture.FormulaRate", timeoutMs=2500)
        check("Restored adjacent rate retained its original value after the rejected edit",
              display("GridFixture.FormulaRate")["result"]["element"]["Name"] == "1.25")

    def verify_toggle_cells():
        region = {"name": "应用范围", "controlType": "Group"}
        base = dict(windowHandle=hwnd, rowKey="1.1.3", rowName="建筑灯光亮化改造", column="选择", within=region)
        adjacent = dict(base, rowKey="1.1.4", rowName="相邻工程")
        three_state = dict(base, rowKey="1.1.5", rowName="三态工程")
        witness = "ToggleFixture.Witness"
        tree = capture("rangeTree", call("get_ui_tree", windowHandle=hwnd, **region,
                                         view="Raw", interactiveOnly=False))
        boxes = [n for n in tree["nodes"] if n["ControlType"] == "CheckBox"]
        check("Range UIA peers expose three unnamed checkboxes", len(boxes) == 3
              and all(not n["Name"] and not n["AutomationId"] for n in boxes), boxes)
        check("Both groups initially have selected rows, including an identical key outside scope",
              state(witness) == "True|True|True|0" and call("grid_cell", action="ReadToggle", **base)["toggleState"] == "On")
        result = capture("clearAdjacent", call("grid_cell", action="SetToggle", isChecked=False, **adjacent))
        check("Set changes only the identified row and does not send pointer or keyboard input",
              result["toggleState"] == "Off" and result["changed"] is True
              and result["diagnostics"]["toggleStatus"] == "applied"
              and result["diagnostics"]["pointerStatus"] == result["diagnostics"]["sendStatus"] == "not_sent"
              and state(witness) == "True|False|True|1", result)
        again = capture("alreadyClear", call("grid_cell", action="SetToggle", isChecked=False, **adjacent))
        check("Requesting the current state does not invoke Toggle again", again["changed"] is False
              and again["diagnostics"]["toggleStatus"] == "unchanged" and state(witness) == "True|False|True|1", again)
        set_target = capture("setTarget", call("grid_cell", action="SetToggle", isChecked=False, **base))
        check("Same row key in another group is untouched", set_target["toggleState"] == "Off"
              and state(witness) == "False|False|True|2", set_target)
        call("grid_cell", action="SetToggle", isChecked=True, **base)
        check("Independent readback confirms only the target is selected in the range",
              call("grid_cell", action="ReadToggle", **base)["toggleState"] == "On"
              and call("grid_cell", action="ReadToggle", **adjacent)["toggleState"] == "Off"
              and state(witness) == "True|False|True|3")
        wrong = capture("wrongRowLabel", tool_payload(client, "grid_cell", action="SetToggle", isChecked=False,
                                                      **dict(base, rowName="相邻工程")))
        check("A wrong row label stops before changing anything", wrong["reason"] == "grid_row_name_mismatch"
              and wrong["grid"]["toggleStatus"] == "not_started" and state(witness) == "True|False|True|3", wrong)
        mixed = capture("indeterminate", tool_payload(client, "grid_cell", action="SetToggle", isChecked=True, **three_state))
        check("Indeterminate state is readable and the setter rejects it before mutation",
              mixed["reason"] == "grid_toggle_state_unavailable" and mixed["grid"]["toggleStatus"] == "not_started"
              and call("grid_cell", action="ReadToggle", **three_state)["toggleState"] == "Indeterminate", mixed)
        call("click_element", windowHandle=hwnd, automationId="ToggleFixture.DuplicateCell", action="Invoke")
        ambiguous = capture("duplicateCheckbox", tool_payload(client, "grid_cell", action="SetToggle", isChecked=False, **base))
        check("Two checkbox candidates at one row-column intersection cause no write",
              ambiguous["reason"] == "grid_toggle_not_unique" and ambiguous["grid"]["resolution"]["cellCount"] == 2
              and ambiguous["grid"]["toggleStatus"] == "not_started" and state(witness) == "True|False|True|3", ambiguous)
        save_image("fixture-toggle", hwnd)

    def verify_fixture():
        nonlocal client, hwnd
        client = smoke.StdioClient(server, output)
        initialize = client.request("initialize", {"protocolVersion": "2024-11-05", "capabilities": {},
                                    "clientInfo": {"name": "grid-cell-fixture", "version": "1.0"}})
        check("MCP initialized", "result" in initialize)
        client.notify("notifications/initialized")
        tools = client.request("tools/list")["result"]["tools"]
        schemas = {entry["name"]: entry["inputSchema"].get("properties", {}) for entry in tools}
        check("Semantic grid tool inputs are advertised without fixed points",
              {"windowHandle", "rowKey", "column", "rowName", "action", "value", "commitKey", "commitColumn"}
              .issubset(schemas["grid_cell"])
              and not {"x", "y"}.intersection(schemas["grid_cell"]))
        args = "--grid-toggle-fixture" if options.toggle_only else "--grid-cell-fixture"
        expected_window_id = "ToggleFixture.Main" if options.toggle_only else "GridFixture.Main"
        launch = capture("launch", call("launch_or_attach", exePath=str(fixture), args=args))
        pid, hwnd = launch["processId"], launch["window"]["handle"]
        processes = capture_owned()
        check("Exact disposable Fixture PID and HWND identified", launch["startedByServer"]
              and launch["window"]["automationId"] == expected_window_id and processes[pid]["path"] == fixture_path
              and (pid, processes[pid]["created"]) in owned)
        if options.toggle_only:
            check("Toggle arguments are advertised", {"within", "isChecked"}.issubset(schemas["grid_cell"]))
            verify_toggle_cells()
            return
        if not options.formula_only:
            raw = capture("rawBefore", call("get_ui_tree", windowHandle=hwnd, view="Raw", interactiveOnly=False))
            check("Raw providers expose flat Text labels and repeated values", sum(node["Name"] == "0.00"
                  and node["ControlType"] == "Text" for node in raw["nodes"]) >= 4
                  and all(node["ControlType"] != "DataGrid" for node in raw["nodes"]))
            expected_selection = capture("selectionBefore", selection())
            check("Independent selection begins with only the sibling selected",
                  expected_selection == {"count": "1", "target": "Off", "sibling": "On"}, expected_selection)
            before_price = capture("priceBefore", grid_success("Read", PRICE))
            check("Two equal display amounts resolve independently without an amount locator",
                  before_price["text"] == read(PRICE, SIBLING, SIBLING_NAME) == "0.00")
            column = capture("projectCodeColumn", call("read_grid_column", windowHandle=hwnd, columnName="工程编号"))
            check("The column snapshot contains exactly the two fixture codes in vertical order",
                  not column["truncated"] and [cell["text"] for cell in column["cells"]] == [KEY, SIBLING]
                  and column["cells"][0]["y"] < column["cells"][1]["y"], column)

        save_image("fixture-before", hwnd)
        desired = {"window": hwnd, "pid": pid}
        if options.activation_gate:
            (output / "activation-target.json").write_text(json.dumps(desired), encoding="utf-8")
            wait_for((output / "activation-complete").exists, "Fixture activation was not released", 35)
        if foreground() != desired:
            capture("requestedFixtureForeground", call("activate_window", windowHandle=hwnd))
        capture("fixtureForeground", wait_for(lambda: foreground() == desired and desired, "Owned Fixture not foreground", 35))
        if options.formula_only:
            verify_overflow(pid)
            return
        pointer = capture("clickPatternlessRowName", call("click_element", windowHandle=hwnd, name=NAME,
                                                          controlType="Text", action="PointerClick"))
        check("PointerClick hits the exact patternless label as confirmed by the Fixture",
              pointer["scope"]["pointerStatus"] == "sent"
              and wait_for(lambda: state("GridFixture.LastSelected") == KEY, "Target label did not receive the click"), pointer)
        selected = capture("selectRow", grid_success("Select", PROJECT, row=SIBLING, row_name=SIBLING_NAME))
        check("One click reaches the exact sibling with a second same-name header below the row, and preserves values and checkboxes",
              wait_for(lambda: state("GridFixture.LastSelected") == SIBLING, "Sibling anchor did not receive the click")
              and selected["diagnostics"]["pointerStatus"] == "sent"
              and selected["diagnostics"]["resolution"]["headerCount"] == 2
              and selected["diagnostics"]["resolution"]["headersAboveRowCount"] == 1
              and selected["diagnostics"]["textWriteStatus"] == "not_started"
              and selected["diagnostics"]["sendStatus"] == "not_sent"
              and state("GridFixture.LastEditor") == "none" and selection() == expected_selection, selected)
        double_click = capture("businessDoubleClick", grid_success("DoubleClick", PRICE, activateWindow=True))
        check("DoubleClick reports input independently of the editor contract and writes no value",
              double_click["diagnostics"]["pointerStatus"] == "sent"
              and double_click["diagnostics"]["textWriteStatus"] == "not_started"
              and wait_for(lambda: state("GridFixture.LastEditor") == KEY + "|" + PRICE, "Double-click handler did not run")
              and state("GridFixture.LastCommit") == "none", double_click)
        call("click_element", windowHandle=hwnd, automationId="GridFixture.ResetEditor", action="Invoke")
        activated = capture("activateEditor", grid_success("Activate", PRICE, row=SIBLING, row_name=SIBLING_NAME))
        check("Activate opens and verifies the exact editor without writing, submitting, or pressing a key",
              state("GridFixture.LastEditor") == SIBLING + "|" + PRICE
              and state("GridFixture.CellEditor") == "0.00" and state("GridFixture.LastCommit") == "none"
              and activated["diagnostics"]["textWriteStatus"] == "not_started"
              and activated["diagnostics"]["sendStatus"] == "not_sent", activated)
        call("click_element", windowHandle=hwnd, automationId="GridFixture.ResetEditor", action="Invoke")
        price_edit = capture("priceEdit", grid_success("Edit", PRICE, value="200000"))
        check("Actual editor and commit identify exactly the 1.1.1 control-price slot",
              state("GridFixture.LastEditor") == KEY + "|" + PRICE and
              state("GridFixture.LastCommit") == KEY + "|" + PRICE + "|200000"
              and state("GridFixture.LastCommitKey") == "Tab"
              and price_edit["diagnostics"]["textWriteStatus"] == "written"
              and price_edit["diagnostics"]["sendStatus"] == "sent", price_edit)
        check("Amount readback changed only intended slot and checkboxes remain unchanged",
              read(PRICE) == "200000" and read(PRICE, SIBLING, SIBLING_NAME) == "0.00"
              and read(PERCENT) == "0.00" and read(TOTAL) == "0.00" and selection() == expected_selection)

        call("click_element", windowHandle=hwnd, automationId="GridFixture.Shift", action="Invoke")
        def read_shifted_price():
            current = grid_success("Read", PRICE)
            return current if current["cell"]["rowBounds"] != before_price["cell"]["rowBounds"] else None
        shifted_price = capture("priceAfterLayoutMove", wait_for(read_shifted_price, "Fixture layout did not move"))
        check("Fixture moved the anchored row and price hit-test point without changing price",
              shifted_price["cell"]["resolvedPoint"] != before_price["cell"]["resolvedPoint"]
              and shifted_price["text"] == "200000")
        percentage_edit = capture("percentageEditAfterMove", grid_success("Edit", PERCENT, value="90", commitKey="Enter"))
        check("Changed layout still commits the same semantic target row and different exact column",
              state("GridFixture.LastCommit") == KEY + "|" + PERCENT + "|90"
              and state("GridFixture.LastCommitKey") == "Enter"
              and read(PERCENT) == "90" and read(PERCENT, SIBLING, SIBLING_NAME) == "0.00"
              and read(PRICE) == "200000" and selection() == expected_selection, percentage_edit)
        total_edit = capture("totalEditBySameRowAnchor", grid_success("Edit", TOTAL, value="180000", commitColumn=PROJECT))
        check("Verified same-row anchor transferred focus and committed without sending a key",
              state("GridFixture.LastCommit") == KEY + "|" + TOTAL + "|180000"
              and state("GridFixture.LastCommitKey") == "Anchor"
              and read(TOTAL) == "180000" and read(TOTAL, SIBLING, SIBLING_NAME) == "0.00"
              and selection() == expected_selection
              and total_edit["diagnostics"]["commitColumn"] == PROJECT
              and total_edit["diagnostics"]["commitStatus"] == "read_back"
              and total_edit["diagnostics"]["sendStatus"] == "not_sent", total_edit)
        save_image("scope-after-edit", hwnd)

        previous = state("GridFixture.LastCommit")
        call("click_element", windowHandle=hwnd, automationId="GridFixture.RedirectEditor", action="Invoke")
        wrong_editor = capture("wrongEditor", grid("Edit", TOTAL, value="320000"))
        check("Wrong focused editor is rejected after pointer input and before text or Enter",
              wrong_editor["ok"] is False and wrong_editor["reason"] == "grid_editor_unavailable"
              and wrong_editor["grid"]["pointerStatus"] == "sent"
              and wrong_editor["grid"]["textWriteStatus"] == "not_started"
              and wrong_editor["grid"]["sendStatus"] == "not_sent" and
              state("GridFixture.LastEditor") == KEY + "|" + PROJECT and
              state("GridFixture.CellEditor") == "180000"
              and state("GridFixture.LastCommit") == previous and read(TOTAL) == "180000"
              and selection() == expected_selection, wrong_editor)
        call("click_element", windowHandle=hwnd, automationId="GridFixture.ResetEditor", action="Invoke")

        menu_open = capture("openContextMenu", grid_success("OpenContextMenu", PROJECT))
        wait_for(lambda: state("GridFixture.LastMenu") == KEY, "Actual right-click route was not the intended row")
        check("Opening the actual row context menu preserves controlled selection",
              selection() == expected_selection and menu_open["diagnostics"]["pointerStatus"] == "sent", menu_open)
        menu = capture("menuItem", call("get_element_state", windowHandle=hwnd, name="批量选中",
                                       controlType="MenuItem", includeOwnedPopups=True))
        check("Menu exposes expected named real Invoke action", "Invoke" in menu["patterns"], menu)
        save_image("scope-context-menu", menu["scope"]["matchedRoot"]["handle"])
        call("click_element", windowHandle=hwnd, name="批量选中", controlType="MenuItem",
             includeOwnedPopups=True, action="Invoke")
        capture("afterMenuSelection", wait_selection({"count": "2", "target": "On", "sibling": "On"}))
        wait_for(lambda: grid("Read", PROJECT).get("ok") is True, "Fixture grid did not become readable after menu selection")
        grid_success("OpenContextMenu", PROJECT)
        call("click_element", windowHandle=hwnd, name="撤销勾选", controlType="MenuItem",
             includeOwnedPopups=True, action="Invoke")
        cleared = capture("afterMenuRevoke", wait_selection({"count": "0", "target": "Off", "sibling": "Off"}))
        check("Actual menu actions update the independent checked-row count", cleared["count"] == "0")

        call("wait_for_element", windowHandle=hwnd, automationId="GridFixture.DuplicateKey", timeoutMs=2500)
        call("click_element", windowHandle=hwnd, automationId="GridFixture.DuplicateKey", action="Invoke")
        wait_for(lambda: any(node["Name"] == "第二个相同编号" for node in
                            call("get_ui_tree", windowHandle=hwnd, view="Raw", interactiveOnly=False)["nodes"]),
                 "Fixture duplicate row was not presented to UIA")
        duplicate = capture("duplicateKey", grid("Edit", PRICE, row_name=None, value="wrong fixture amount"))
        check("Ambiguous key is rejected without replacing prior commit or activating a new editor",
              duplicate["ok"] is False and duplicate["reason"] == "grid_anchor_not_unique"
              and duplicate["grid"]["pointerStatus"] == "not_sent"
              and state("GridFixture.LastCommit") == previous
              and state("GridFixture.LastEditor") == KEY + "|" + PROJECT, duplicate)

        verify_overflow(pid)

    try:
        verify_fixture()
        report["status"] = "PASS"
    except Exception as error:
        report["failure"] = f"{type(error).__name__}: {error}"
    finally:
        if client:
            try:
                snapshot = capture_owned()
                for (pid, created), record in owned.items():
                    if record["path"] == fixture_path and snapshot.get(pid, {}).get("created") == created:
                        report["cleanup"].append(smoke.terminate_verified_process(record))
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
            (output / "protocol.json").write_text(json.dumps(client.events, ensure_ascii=False, indent=2), encoding="utf-8")
        (output / "report.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps({"status": report["status"], "failure": report.get("failure"),
                      "assertions": len(report["assertions"]), "report": str(output / "report.json")}))
    return 0 if report["status"] == "PASS" else 1


if __name__ == "__main__":
    sys.exit(main())
