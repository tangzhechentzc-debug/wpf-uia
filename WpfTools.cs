using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;

namespace WpfAutomationMcp;

// A hung third-party UIA provider must not hang the MCP protocol loop. Only the
// private UIA worker is terminated on timeout; the user's application is untouched.
public sealed class UiaWorker : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private Process? worker;

    public async Task<string> Call(string method, object arguments, int timeoutMs, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToElement(arguments);
        var operationId = KeyboardOperation.Requested(method, payload) ? Guid.NewGuid().ToString("N") : null;
        try { await gate.WaitAsync(cancellationToken); }
        catch (OperationCanceledException ex) when (operationId != null)
        {
            return WorkerError(ex, operationId, "worker_cancelled", dispatched: false);
        }
        bool dispatched = false;
        try
        {
            if (worker == null || worker.HasExited)
            {
                worker?.Dispose();
                worker = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--uia-worker")
                {
                    UseShellExecute = false, RedirectStandardInput = true,
                    RedirectStandardOutput = true, CreateNoWindow = true
                }) ?? throw new InvalidOperationException("Cannot start the UIA worker.");
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeoutMs);
            var request = JsonSerializer.Serialize(new { method, arguments = payload, operationId,
                deadlineTick = Environment.TickCount64 + timeoutMs });
            deadline.Token.ThrowIfCancellationRequested();
            // A failed write or flush may still have handed a complete request to the worker.
            dispatched = true;
            await worker.StandardInput.WriteLineAsync(request.AsMemory(), deadline.Token);
            await worker.StandardInput.FlushAsync(deadline.Token);
            var read = worker.StandardOutput.ReadLineAsync(deadline.Token).AsTask();
            // A worker-launched client can inherit the pipe handle and delay EOF after worker exit.
            var exited = worker.WaitForExitAsync(deadline.Token);
            try
            {
                var completed = await Task.WhenAny(read, exited);
                if (completed == exited && !read.IsCompletedSuccessfully)
                {
                    await exited;
                    throw new IOException("UIA worker exited. Call launch_or_attach again.");
                }
                return await read ?? throw new IOException("UIA worker pipe closed. Call launch_or_attach again.");
            }
            finally { deadline.Cancel(); }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            var workerExited = worker?.HasExited == true;
            StopWorker();
            var reason = ex is IOException || workerExited ? "worker_pipe_failure" :
                cancellationToken.IsCancellationRequested ? "worker_cancelled" : "worker_timeout";
            return WorkerError(ex, operationId, reason, dispatched);
        }
        finally { gate.Release(); }
    }

    private static string WorkerError(Exception ex, string? operationId, string reason, bool dispatched)
    {
        const string recovery = "Application state may have changed; inspect it after launch_or_attach before retrying an action.";
        var error = !dispatched && operationId != null ? "Keyboard request did not reach the UIA worker." :
            "UIA worker stopped after timeout/cancellation or pipe failure. " + recovery;
        if (operationId == null) return JsonSerializer.Serialize(new { ok = false, error, detail = ex.Message });
        return JsonSerializer.Serialize(new { ok = false, error, detail = ex.Message, keyboard = new
        {
            operationId, operation = "set_text", phase = dispatched ? "worker_response_unavailable" : "before_dispatch",
            keys = new[] { "Enter" }, diagnosticsAvailable = false, diagnosticsMissingReason = reason, failureReason = reason,
            textWriteStatus = dispatched ? "unknown" : "not_started", sendStatus = dispatched ? "unknown" : "not_sent"
        } });
    }

    private void StopWorker()
    {
        if (worker == null) return;
        try
        {
            if (!worker.HasExited) worker.Kill(); // The app may be a child and must survive.
        }
        catch (InvalidOperationException) when (worker.HasExited) { }
        catch (Win32Exception) when (worker.HasExited) { }
        finally
        {
            worker.Dispose();
            worker = null;
        }
    }

    public void Dispose() => StopWorker();
}

public sealed record ElementScopeLocator(
    [property: JsonPropertyName("automationId")] string? AutomationId = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("controlType")] string? ControlType = null);

[McpServerToolType]
public sealed class WpfTools(UiaWorker worker)
{
    [McpServerTool(Name = "launch_or_attach"), Description("Attach to a unique process matching exePath/processName, or launch exePath. Checks actual bitness. Returns PID, ownership and active window. Does not close existing applications.")]
    public Task<string> LaunchOrAttach(string? exePath = null, string? args = null, string? processName = null, CancellationToken cancellationToken = default) =>
        worker.Call("launch_or_attach", new { exePath, args, processName }, 35000, cancellationToken);

    [McpServerTool(Name = "get_ui_tree", ReadOnly = true), Description("Bounded UIA tree in the attached application's active/modal window or explicit windowHandle. Optional exact subtree locator, Control or Raw view, and owned popup lookup after expansion. Max depth 1-12, 120 nodes, 16000 characters, 5 seconds traversal.")]
    public Task<string> GetUiTree(int maxDepth = 4, bool interactiveOnly = true, long? windowHandle = null,
        string? automationId = null, string? name = null, string? controlType = null, string? view = null,
        bool includeOwnedPopups = false, CancellationToken cancellationToken = default) =>
        worker.Call("get_ui_tree", new { maxDepth, interactiveOnly, windowHandle, automationId, name, controlType, view, includeOwnedPopups }, 10000, cancellationToken);

    [McpServerTool(Name = "click_element"), Description("Unique exact locator in the active window or explicit windowHandle. Optional within selects one visible ancestor by exact AutomationId/Name/ControlType within that HWND. Optional action Auto, Invoke, Toggle, Select, Expand, Collapse, or explicit PointerClick (requires windowHandle, verifies exact UIA hit and foreground; no popup search). For a verified Invoke-only popup opener, trackPopup records the window baseline. includeOwnedPopups searches only newly visible owned popups after that action or Expand.")]
    public Task<string> ClickElement(string? automationId = null, string? name = null, string? controlType = null, long? windowHandle = null,
        string? action = null, bool includeOwnedPopups = false, bool trackPopup = false, CancellationToken cancellationToken = default, ElementScopeLocator? within = null) =>
        worker.Call("click_element", new { automationId, name, controlType, windowHandle, action, includeOwnedPopups, trackPopup, within }, 10000, cancellationToken);

    [McpServerTool(Name = "set_text"), Description("Set text using writable ValuePattern. Optional pressEnter sends Enter only after verifying foreground window and keyboard focus on the exact element. Password controls are never read back.")]
    public Task<string> SetText(string text, string? automationId = null, string? name = null, bool pressEnter = false, string? controlType = null,
        long? windowHandle = null, CancellationToken cancellationToken = default, ElementScopeLocator? within = null) =>
        worker.Call("set_text", new { automationId, name, text, pressEnter, controlType, windowHandle, within }, 10000, cancellationToken);

    [McpServerTool(Name = "wait_for_element", ReadOnly = true), Description("Poll for a unique, visible and enabled element in active/modal window. timeoutMs 1-30000; explicit timeout/ambiguous errors. Optional ControlType disambiguates Name.")]
    public Task<string> WaitForElement(string? automationId = null, string? name = null, int timeoutMs = 5000, string? controlType = null,
        long? windowHandle = null, bool includeOwnedPopups = false, CancellationToken cancellationToken = default,
        ElementScopeLocator? within = null) =>
        worker.Call("wait_for_element", new { automationId, name, timeoutMs, controlType, windowHandle, includeOwnedPopups, within }, Math.Clamp(timeoutMs, 1, 30000) + 5000, cancellationToken);

    [McpServerTool(Name = "get_element_state", ReadOnly = true), Description("Read a unique element's value, toggle/selection state and supported patterns. GridPattern reads at most 10 rows x 8 columns, with totals/truncation. Virtualized/offscreen cells may be unavailable.")]
    public Task<string> GetElementState(string? automationId = null, string? name = null, string? controlType = null, long? windowHandle = null,
        bool includeOwnedPopups = false, CancellationToken cancellationToken = default, ElementScopeLocator? within = null) =>
        worker.Call("get_element_state", new { automationId, name, controlType, windowHandle, includeOwnedPopups, within }, 10000, cancellationToken);

    [McpServerTool(Name = "grid_cell"), Description("Resolve a visible grid cell by an exact rowKey and column header within an explicit windowHandle. Read, Select, DoubleClick, Activate, Edit, or OpenContextMenu. Select and DoubleClick send a verified click or double-click; check the resulting page state separately. Activate opens and verifies the focused cell editor without writing; expandEditor expands the verified ComboBox. Edit writes through the focused cell editor and reads back after the commit. activateOnSingleClick opts Edit or Activate into one click. activateWindow explicitly activates the target before input. Optional rowName checks row identity; endRowKey scopes a context-menu range. Never retry uncertain actions automatically. ReadToggle and SetToggle require within and locate an exact checkbox at the scoped row and column. SetToggle requires boolean isChecked, calls TogglePattern at most once and verifies the result.")]
    public Task<string> GridCell(long windowHandle, string rowKey, string column, string action = "Read",
        string? rowName = null, string? value = null, string? endRowKey = null, string? commitKey = null, string? commitColumn = null,
        bool expandEditor = false, bool activateOnSingleClick = false, bool activateWindow = false,
        CancellationToken cancellationToken = default, ElementScopeLocator? within = null, bool? isChecked = null) =>
        worker.Call("grid_cell", new { windowHandle, rowKey, column, action, rowName, value, endRowKey, commitKey, commitColumn, expandEditor, activateOnSingleClick, activateWindow, within, isChecked }, 15000, cancellationToken);

    [McpServerTool(Name = "read_grid_column", ReadOnly = true), Description("Read a bounded snapshot of visible non-empty Text cells aligned with a unique Text header in its immediate UIA parent. Requires an exact columnName and windowHandle. Optional within scopes the header. Sibling scrollbars report range when available. Cells outside the viewport and virtualized cells are not included.")]
    public Task<string> ReadGridColumn(long windowHandle, string columnName, ElementScopeLocator? within = null,
        CancellationToken cancellationToken = default) =>
        worker.Call("read_grid_column", new { windowHandle, name = columnName, controlType = "Text", within }, 10000, cancellationToken);

    [McpServerTool(Name = "activate_window"), Description("Explicitly bring a verified top-level window of the attached process to the foreground. Checks the actual foreground HWND; no key or click is sent.")]
    public Task<string> ActivateWindow(long windowHandle, CancellationToken cancellationToken = default) =>
        worker.Call("activate_window", new { windowHandle }, 5000, cancellationToken);

    [McpServerTool(Name = "wait_for_window", ReadOnly = true), Description("Wait for a unique visible enabled top-level window with exact native title in the attached process. Uses native discovery only, no UIA tree traversal or focus change. Returns native-visible-enabled, NOT UIA/control readiness; query the next control before acting. timeoutMs 1-30000.")]
    public Task<string> WaitForWindow(string title, int timeoutMs = 5000, CancellationToken cancellationToken = default) =>
        worker.Call("wait_for_window", new { title, timeoutMs }, Math.Clamp(timeoutMs, 1, 30000) + 5000, cancellationToken);
}
