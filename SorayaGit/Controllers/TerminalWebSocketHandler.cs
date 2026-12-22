using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using SorayaGit.Data;
using SorayaGit.Services;

namespace SorayaGit.Controllers;

/// <summary>
/// WebSocket middleware that spawns a shell process (cmd.exe on Windows, bash on Linux)
/// scoped to a repository directory and pipes stdin/stdout/stderr between the WebSocket and process.
/// </summary>
public static class TerminalWebSocketHandler
{
    public static void MapTerminalWebSocket(this WebApplication app)
    {
        app.Map("/ws/terminal/{repoName}", async (HttpContext context, string repoName) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsync("WebSocket connection expected.");
                return;
            }

            // Verify user is authenticated via cookie or query param
            var authService = context.RequestServices.GetRequiredService<IAuthService>();
            var sessionId = context.Request.Cookies["session"];
            if (string.IsNullOrEmpty(sessionId))
                sessionId = context.Request.Query["session"].FirstOrDefault();
            if (string.IsNullOrEmpty(sessionId))
            {
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Unauthorized.");
                return;
            }

            var user = await authService.GetUserBySessionAsync(sessionId);
            if (user == null)
            {
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Unauthorized.");
                return;
            }

            // A terminal is arbitrary command execution — require write access to the repo.
            if (!await WebSocketRepoAuthz.AuthorizeAsync(context, user, repoName, requireWrite: true))
                return;

            // Resolve the repo working directory
            var adminService = context.RequestServices.GetRequiredService<IAdminService>();
            var config = context.RequestServices.GetRequiredService<IConfiguration>();
            var systemSettings = await adminService.GetSystemSettingsAsync();
            var projectRoot = !string.IsNullOrEmpty(systemSettings.ProjectRoot)
                ? systemSettings.ProjectRoot
                : config["Git:ProjectRoot"] ?? config["Git:ReposPath"] ?? "/repos";
            var repoPath = Path.Combine(projectRoot, repoName);

            // Validate path exists — check bare repo variants
            if (!GitStorage.Exists(repoPath))
            {
                var dotGit = repoPath + ".git";
                if (GitStorage.Exists(dotGit))
                    repoPath = dotGit;
                else
                {
                    var nested = Path.Combine(repoPath, repoName + ".git");
                    if (GitStorage.Exists(nested))
                        repoPath = nested;
                }
            }

            using var ws = await context.WebSockets.AcceptWebSocketAsync();
            using var copy = GitStorage.Sql != null && GitStorage.Exists(repoPath) ? await GitStorage.CheckoutAsync(repoPath) : null;
            await HandleTerminalSession(ws, copy?.Path ?? repoPath, context.RequestAborted);
        });
    }

    private static async Task HandleTerminalSession(WebSocket ws, string workingDirectory, CancellationToken cancellationToken)
    {
        var isWindows = OperatingSystem.IsWindows();
        var actualWorkDir = Directory.Exists(workingDirectory) ? workingDirectory : Environment.CurrentDirectory;

        ProcessStartInfo psi;

        if (isWindows)
        {
            psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "",
                WorkingDirectory = actualWorkDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
        }
        else
        {
            // Use 'script' to create a pseudo-TTY so bash behaves interactively
            // script -q /dev/null spawns a shell with a real PTY
            psi = new ProcessStartInfo
            {
                FileName = "/usr/bin/script",
                Arguments = "-q -c /bin/bash /dev/null",
                WorkingDirectory = actualWorkDir,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
        }

        // Set TERM for better compatibility
        psi.Environment["TERM"] = "xterm-256color";

        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process == null)
            {
                await ws.CloseAsync(WebSocketCloseStatus.InternalServerError, "Failed to start shell process.", cancellationToken);
                return;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            // Task to read from process stdout and send to WebSocket
            var stdoutTask = Task.Run(async () =>
            {
                var buffer = new byte[4096];
                try
                {
                    var stream = process.StandardOutput.BaseStream;
                    int bytesRead;
                    while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token)) > 0)
                    {
                        if (ws.State == WebSocketState.Open)
                        {
                            await ws.SendAsync(
                                new ArraySegment<byte>(buffer, 0, bytesRead),
                                WebSocketMessageType.Text,
                                true,
                                cts.Token);
                        }
                        else break;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception) { }
            }, cts.Token);

            // Task to read from process stderr and send to WebSocket
            var stderrTask = Task.Run(async () =>
            {
                var buffer = new byte[4096];
                try
                {
                    var stream = process.StandardError.BaseStream;
                    int bytesRead;
                    while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token)) > 0)
                    {
                        if (ws.State == WebSocketState.Open)
                        {
                            await ws.SendAsync(
                                new ArraySegment<byte>(buffer, 0, bytesRead),
                                WebSocketMessageType.Text,
                                true,
                                cts.Token);
                        }
                        else break;
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception) { }
            }, cts.Token);

            // Task to read from WebSocket and write to process stdin
            var stdinTask = Task.Run(async () =>
            {
                var buffer = new byte[4096];
                try
                {
                    while (ws.State == WebSocketState.Open && !cts.Token.IsCancellationRequested)
                    {
                        var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            break;
                        }
                        if (result.MessageType == WebSocketMessageType.Text || result.MessageType == WebSocketMessageType.Binary)
                        {
                            var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                            if (!process.HasExited)
                            {
                                await process.StandardInput.WriteAsync(text);
                                await process.StandardInput.FlushAsync();
                            }
                        }
                    }
                }
                catch (OperationCanceledException) { }
                catch (WebSocketException) { }
                catch (Exception) { }
            }, cts.Token);

            // Wait for any task to finish (process exit, WebSocket close, or cancellation)
            var processExitTask = process.WaitForExitAsync(cts.Token);
            await Task.WhenAny(stdinTask, processExitTask);

            // Cancel remaining tasks
            cts.Cancel();

            // Clean up
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch { }
            }

            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Terminal session ended.", CancellationToken.None);
                }
                catch { }
            }
        }
        catch (Exception)
        {
            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.InternalServerError, "Terminal error.", CancellationToken.None);
                }
                catch { }
            }
        }
        finally
        {
            if (process != null && !process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch { }
            }
            process?.Dispose();
        }
    }
}
