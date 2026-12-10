using System;
using System.Collections.Generic;
using System.Linq;
using Remotely.Agent.Services.Linux;

public static class SessionSelectorTests
{
    private static string Desktop(uint uid, bool remote, string seat, string active = "yes") =>
        $"User={uid}\nClass=user\nType=wayland\nActive={active}\nRemote={(remote ? "yes" : "no")}\nSeat={seat}";

    private static void Check(string name, uint? expected, params string[] sessions)
    {
        var data = sessions.Prepend("User=42\nClass=greeter\nType=wayland\nActive=yes\nRemote=no\nSeat=seat0").ToArray();
        string Loginctl(string args) => args.StartsWith("list-sessions ")
            ? string.Join("\n", Enumerable.Range(0, data.Length))
            : data[int.Parse(args.Split(' ')[1])];
        uint? actual;
        try { actual = WaylandSessionSelector.FromGreeter(Loginctl); }
        catch (InvalidOperationException) { actual = null; }
        if (actual != expected) throw new Exception($"Failed: {name}");
        Console.WriteLine($"PASS {name}");
    }

    public static void Main()
    {
        var local = Desktop(1000, false, "seat0");
        var remote = Desktop(1000, true, "");
        Check("local desktop", 1000, local);
        Check("remote desktop", 1000, remote);
        Check("greeter only", null);
        Check("other seat", null, Desktop(1001, false, "seat1"));
        Check("inactive desktop", null, Desktop(1001, false, "seat0", "no"));
        Check("two active users", null, local, Desktop(1001, true, ""));
        Check("two desktops sharing a user manager", null, local, remote);
    }
}
