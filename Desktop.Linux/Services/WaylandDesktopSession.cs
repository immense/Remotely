using System.Buffers.Binary;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Extensions.Logging;
using Remotely.Desktop.Native.Linux;
using Remotely.Desktop.Shared.Abstractions;
using Remotely.Desktop.Shared.Enums;
using Remotely.Desktop.Shared.Services;
using Remotely.Shared.Primitives;
using SkiaSharp;

namespace Remotely.Desktop.Linux.Services;

internal sealed class WaylandDesktopSession(IAppState app, IImageHelper images, ILogger<WaylandDesktopSession> logger)
    : IScreenCapturer, IKeyboardMouseInput
{
    private readonly object _lifetimeLock = new();
    private readonly object _inputLock = new();
    private Process? _helper;
    private bool _stopped;
    private SKBitmap? _current, _previous;
    private bool _firstFrame;

    public event EventHandler<Rectangle>? ScreenChanged;
    public bool CaptureFullscreen { get; set; } = true;
    public Rectangle CurrentScreenBounds { get; private set; }
    public bool IsGpuAccelerated => false;
    public string SelectedScreen => "0";
    public IEnumerable<string> GetDisplayNames() => [SelectedScreen];
    public int GetScreenCount() => 1;
    public Rectangle GetVirtualScreenBounds() => CurrentScreenBounds;
    public void SetSelectedScreen(string displayName) { } // The portal owns source selection.

    public void Init()
    {
        using var script = typeof(WaylandDesktopSession).Assembly.GetManifestResourceStream("Remotely.Wayland.portal.py")
            ?? throw new InvalidOperationException("Embedded Wayland helper is missing.");
        using var reader = new StreamReader(script);
        var start = new ProcessStartInfo("/usr/bin/python3")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "-I", "-c", reader.ReadToEnd() }
        };
        if (app.Mode == AppMode.Unattended && !string.IsNullOrWhiteSpace(app.OrganizationId) &&
            Uri.TryCreate(app.Host, UriKind.Absolute, out var server))
        {
            // Grant scope is local to the OS user, server and organization.
            var identity = server.GetLeftPart(UriPartial.Path).TrimEnd('/') + "\n" + app.OrganizationId;
            start.ArgumentList.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                Encoding.UTF8.GetBytes(identity))));
        }
        lock (_lifetimeLock)
        {
            if (_stopped) throw new OperationCanceledException();
            _helper = Process.Start(start) ?? throw new IOException("Could not start Wayland portal helper.");
            _helper.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not { } line) return;
                if (line.StartsWith("ERROR: ", StringComparison.Ordinal))
                    logger.LogError("Wayland portal: {Detail}", line[7..]);
                else
                    logger.LogInformation("Wayland portal: {Detail}", line);
            };
            _helper.BeginErrorReadLine();
        }
        // Bound both the consent dialog and the wait for the first PipeWire frame.
        int waiting = 1;
        using var timeout = new Timer(_ =>
        {
            if (Interlocked.Exchange(ref waiting, 0) == 0) return;
            logger.LogWarning("Timed out after two minutes waiting for portal consent or the first PipeWire frame.");
            Stop();
        }, null, TimeSpan.FromMinutes(2), Timeout.InfiniteTimeSpan);
        try
        {
            while (!ReadFrame()) { }
        }
        finally
        {
            Interlocked.Exchange(ref waiting, 0);
        }
        _firstFrame = true;
    }

    public Result<SKBitmap> GetNextFrame()
    {
        if (!_firstFrame && !ReadFrame()) return Result.Fail<SKBitmap>("No new PipeWire frame.");
        _firstFrame = false;
        return Result.Ok(_current!);
    }

    private unsafe bool ReadFrame()
    {
        var stream = _helper!.StandardOutput.BaseStream;
        Span<byte> header = stackalloc byte[8];
        stream.ReadExactly(header);
        var width = BinaryPrimitives.ReadInt32LittleEndian(header);
        var height = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        if (width == 0 && height == 0) return false;
        if (width <= 0 || height <= 0 || (long)width * height > 64 * 1024 * 1024)
            throw new InvalidDataException($"Invalid PipeWire frame dimensions: {width} x {height}.");

        var frame = _previous;
        _previous = null;
        if (frame is null || frame.Width != width || frame.Height != height)
        {
            frame?.Dispose();
            frame = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        }
        try
        {
            stream.ReadExactly(new Span<byte>(frame.GetPixels().ToPointer(), frame.ByteCount));
        }
        catch
        {
            frame.Dispose();
            throw;
        }
        frame.NotifyPixelsChanged();
        _previous = _current;
        _current = frame;
        if (CurrentScreenBounds.Size != new Size(width, height))
        {
            CurrentScreenBounds = new Rectangle(0, 0, width, height);
            CaptureFullscreen = true;
            ScreenChanged?.Invoke(this, CurrentScreenBounds);
        }
        return true;
    }

    public SKRect GetFrameDiffArea() => images.GetDiffArea(_current!, _previous, CaptureFullscreen);
    public Result<SKBitmap> GetImageDiff() => images.GetImageDiff(_current!, _previous, CaptureFullscreen);

    public void Stop()
    {
        lock (_lifetimeLock)
        {
            _stopped = true;
            if (_helper is { HasExited: false })
            {
                try { _helper.Kill(); }
                catch (InvalidOperationException) { } // Already exited.
            }
        }
    }

    public void Dispose()
    {
        Stop();
        lock (_lifetimeLock)
        {
            _helper?.Dispose();
            _helper = null;
        }
        _current?.Dispose();
        _previous?.Dispose();
        _current = _previous = null;
    }

    private const int BtnLeft = 0x110, BtnRight = 0x111, BtnMiddle = 0x112;

    private static class PortalCommand
    {
        public const string Move = "move";
        public const string Button = "button";
        public const string Wheel = "wheel";
        public const string Key = "key";
        public const string Release = "release";
    }

    private void Send(params object[] command)
    {
        lock (_inputLock)
        {
            if (_helper is not { HasExited: false } helper) return;
            helper.StandardInput.WriteLine(JsonSerializer.Serialize(command));
        }
    }

    public void SendMouseMove(double percentX, double percentY, IViewer viewer) =>
        Send(PortalCommand.Move, Math.Clamp(percentX, 0, 1), Math.Clamp(percentY, 0, 1));

    public void SendMouseButtonAction(int button, ButtonAction action, double percentX, double percentY, IViewer viewer)
    {
        // Browser order is left, middle, right. Linux uses BTN_LEFT, BTN_RIGHT, BTN_MIDDLE.
        int code = button switch { 0 => BtnLeft, 1 => BtnMiddle, 2 => BtnRight, _ => 0 };
        if (code == 0) return;
        SendMouseMove(percentX, percentY, viewer);
        Send(PortalCommand.Button, code, action == ButtonAction.Down ? 1 : 0);
    }

    public void SendMouseWheel(int deltaY)
    {
        if (deltaY != 0) Send(PortalCommand.Wheel, -Math.Sign(deltaY));
    }

    private void SendKey(string key, int state)
    {
        if (string.IsNullOrEmpty(key)) return;
        var symbol = (int)LibX11.XStringToKeysym(X11KeyNames.FromBrowserKey(key));
        if (symbol == 0 && Rune.TryGetRuneAt(key, 0, out var rune) && rune.Utf16SequenceLength == key.Length)
            symbol = rune.Value <= 0xff ? rune.Value : 0x01000000 | rune.Value;
        if (symbol != 0) Send(PortalCommand.Key, symbol, state);
    }

    public void SendKeyDown(string key) => SendKey(key, 1);
    public void SendKeyUp(string key) => SendKey(key, 0);
    public void SendText(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            var key = rune.Value switch { 10 => "Return", 9 => "Tab", _ => rune.ToString() };
            SendKeyDown(key);
            SendKeyUp(key);
        }
    }
    public void SetKeyStatesUp() => Send(PortalCommand.Release);
    public void ToggleBlockInput(bool toggleOn) { }
}
