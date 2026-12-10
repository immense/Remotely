using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using Remotely.Agent.Interfaces;
using Remotely.Shared.Extensions;
using Remotely.Shared.Models;
using Remotely.Shared.Primitives;
using Remotely.Shared.Services;
using Remotely.Shared.Utilities;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Remotely.Agent.Services.Linux;


public class AppLauncherLinux : IAppLauncher
{
    private readonly ConnectionInfo _connectionInfo;
    private readonly ILogger<AppLauncherLinux> _logger;
    private readonly IProcessInvoker _processInvoker;

    private readonly string _rcBinaryPath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, 
        "Desktop", 
        EnvironmentHelper.DesktopExecutableFileName);

    public AppLauncherLinux(
        IConfigService configService,
        IProcessInvoker processInvoker,
        ILogger<AppLauncherLinux> logger)
    {
        _processInvoker = processInvoker;
        _connectionInfo = configService.GetConnectionInfo();
        _logger = logger;
    }


    public async Task<int> LaunchChatService(string pipeName, string userConnectionId, string requesterName, string orgName, string orgId, HubConnection hubConnection)
    {
        try
        {
            if (!File.Exists(_rcBinaryPath))
            {
                await hubConnection.SendAsync("DisplayMessage",
                    "Chat executable not found on target device.",
                    "Executable not found on device.",
                    "bg-danger",
                    userConnectionId);
            }


            // Start Desktop app.
            await hubConnection.SendAsync("DisplayMessage", $"Starting chat service.", "Starting chat service.", "bg-success", userConnectionId);
            return StartLinuxDesktopApp("--mode", "Chat", "--host", _connectionInfo.Host ?? string.Empty,
                "--pipe-name", pipeName, "--requester-name", requesterName,
                "--org-name", orgName, "--org-id", orgId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while starting chat.");
            await hubConnection.SendAsync("DisplayMessage", "Chat service failed to start on target device.", "Failed to start chat service.", "bg-danger", userConnectionId);
        }
        return -1;
    }

    public async Task LaunchRemoteControl(int targetSessionId, string sessionId, string accessKey, string userConnectionId, string requesterName, string orgName, string orgId, HubConnection hubConnection)
    {
        try
        {
            if (!File.Exists(_rcBinaryPath))
            {
                await hubConnection.SendAsync("DisplayMessage",
                    "Remote control executable not found on target device.",
                    "Executable not found on device.",
                    "bg-danger",
                    userConnectionId);
                return;
            }


            // Start Desktop app.
            await hubConnection.SendAsync("DisplayMessage", "Starting remote control.", "Starting remote control.", "bg-success", userConnectionId);
            StartLinuxDesktopApp("--mode", "Unattended", "--host", _connectionInfo.Host ?? string.Empty,
                "--requester-name", requesterName, "--org-name", orgName, "--org-id", orgId,
                "--session-id", sessionId, "--access-key", accessKey);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while launching remote control.");
            await hubConnection.SendAsync("DisplayMessage", "Remote control failed to start on target device.", "Failed to start remote control.", "bg-danger", userConnectionId);
        }
    }

    public async Task RestartScreenCaster(string[] viewerIds, string sessionId, string accessKey, string userConnectionId, string requesterName, string orgName, string orgId, HubConnection hubConnection, int targetSessionID = -1)
    {
        try
        {
            StartLinuxDesktopApp("--mode", "Unattended", "--host", _connectionInfo.Host ?? string.Empty,
                "--requester-name", requesterName, "--org-name", orgName, "--org-id", orgId,
                "--session-id", sessionId, "--access-key", accessKey);
        }
        catch (Exception ex)
        {
            await hubConnection.SendAsync("SendConnectionFailedToViewers", viewerIds);
            _logger.LogError(ex, "Error while restarting screen caster.");
            throw;
        }
    }

    private int StartLinuxDesktopApp(params string[] arguments)
    {
        var psi = new ProcessStartInfo("sudo") { UseShellExecute = false };
        // Services have no graphical session environment. On Wayland launch through
        // the active seat user's systemd manager, which inherits the desktop environment.
        var session = _processInvoker.InvokeProcessOutput("loginctl", "show-seat seat0 -p ActiveSession --value").Trim();
        if (WaylandSessionSelector.IsValidSessionId(session) &&
            _processInvoker.InvokeProcessOutput("loginctl", $"show-session {session} -p Type --value").Trim() == "wayland")
        {
            var user = _processInvoker.InvokeProcessOutput("loginctl", $"show-session {session} -p User --value").Trim();
            var sessionClass = _processInvoker.InvokeProcessOutput("loginctl", $"show-session {session} -p Class --value").Trim();
            uint uid;
            if (sessionClass == "greeter")
            {
                uid = WaylandSessionSelector.FromGreeter(args => _processInvoker.InvokeProcessOutput("loginctl", args));
                _logger.LogInformation("Using the active remote Wayland desktop of UID {Uid}.", uid);
            }
            else if (!uint.TryParse(user, out uid) || uid == 0 || sessionClass != "user")
                throw new InvalidOperationException("Wayland sharing requires a logged-in desktop user.");

            foreach (var arg in new[] { "-H", "-u", $"#{uid}", "--", "/usr/bin/env",
                $"XDG_RUNTIME_DIR=/run/user/{uid}", $"DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/{uid}/bus",
                "/usr/bin/systemd-run", "--user", "--wait", "--collect", "--quiet",
                "--description=Remotely desktop session", "--setenv=XDG_SESSION_TYPE=wayland" })
                psi.ArgumentList.Add(arg);
            // systemd expands dollar-prefixed arguments in a transient service.
            return Launch(psi, arguments.Select(arg => arg.Replace("$", "$$")).ToArray());
        }

        var xdisplay = ":0";
        var xauthority = string.Empty;
        
        var xResult = TryGetXAuth("Xorg");

        if (!xResult.IsSuccess && TryGetXAuth("Xwayland").IsSuccess)
        {
            throw new InvalidOperationException(
                "Could not identify the active Wayland user on seat0. Start Quick Support from the desktop.");
        }

        if (xResult.IsSuccess)
        {
            xdisplay = xResult.Value.XDisplay;
            xauthority = xResult.Value.XAuthority;
        }
        else
        {
            _logger.LogError("Failed to get X server auth.");
        }
        
        var whoString = _processInvoker.InvokeProcessOutput("who", "")?.Trim();
        var username = "";

        if (!string.IsNullOrWhiteSpace(whoString))
        {
            try
            {
                var whoLines = whoString.Split('\n', StringSplitOptions.RemoveEmptyEntries);

                var whoLine = whoLines.FirstOrDefault(x =>
                    Regex.IsMatch(
                        x.Split(" ", StringSplitOptions.RemoveEmptyEntries).Last(),
                        @"\(:[\d]*\)"));

                if (!string.IsNullOrWhiteSpace(whoLine))
                {
                    var whoSplit = whoLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    username = whoSplit[0];
                    xdisplay = whoSplit.Last().TrimStart('(').TrimEnd(')');
                    xauthority = $"/home/{username}/.Xauthority";
                    psi.ArgumentList.Add("-u");
                    psi.ArgumentList.Add(username);

                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error while getting current X11 user.");
            }
        }

        psi.Environment["DISPLAY"] = xdisplay;
        psi.Environment["XAUTHORITY"] = xauthority;
        return Launch(psi, arguments);
    }

    private int Launch(ProcessStartInfo psi, string[] arguments)
    {
        psi.ArgumentList.Add(_rcBinaryPath);
        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);
        return Process.Start(psi)?.Id ?? throw new InvalidOperationException("Failed to launch desktop app.");
    }

    private Result<XAuthInfo> TryGetXAuth(string xServerProcess)
    {
        try
        {
            var xdisplay = ":0";
            var xauthority = string.Empty;

            var xprocess = _processInvoker
                .InvokeProcessOutput("ps", $"-C {xServerProcess} -f")
                ?.Split(Environment.NewLine)
                ?.FirstOrDefault(x => x.Contains(" -auth "));

            if (string.IsNullOrWhiteSpace(xprocess))
            {
                _logger.LogInformation("{xServerProcess} process not found.", xServerProcess);
                return Result.Fail<XAuthInfo>($"{xServerProcess} process not found.");
            }

            _logger.LogInformation("Resolved X server process: {xprocess}", xprocess);

            var xprocSplit = xprocess
                .Split(" ", StringSplitOptions.RemoveEmptyEntries)
                .ToList();

            var xProcIndex = xprocSplit.IndexWhere(x => x.EndsWith(xServerProcess));
            if (xProcIndex > -1 && xprocSplit[xProcIndex + 1].StartsWith(":"))
            {
                xdisplay = xprocSplit[xProcIndex + 1];
            }

            var authIndex = xprocSplit.IndexOf("-auth");
            if (authIndex > -1)
            {
                xauthority = xprocSplit[authIndex + 1];
            }
            return Result.Ok(new XAuthInfo(xdisplay, xauthority));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while geting X auth for {xServerProcess}.", xServerProcess);
            return Result.Fail<XAuthInfo>($"Error while geting X auth for {xServerProcess}.");
        }
    }
    private record XAuthInfo(string XDisplay, string XAuthority);
}
