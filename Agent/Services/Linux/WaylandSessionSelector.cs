using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Remotely.Agent.Services.Linux;

internal static class WaylandSessionSelector
{
    internal static bool IsValidSessionId(string id) => Regex.IsMatch(id, @"^[a-zA-Z0-9_]+$");

    // A user systemd manager and its portal belong to the UID, not the loginctl ID.
    // Only fall back from GDM when the user's graphical session is unambiguous.
    internal static uint FromGreeter(Func<string, string> loginctl)
    {
        var desktops = new List<(uint User, bool Candidate)>();
        foreach (var line in loginctl("list-sessions --no-legend --no-pager").Split('\n'))
        {
            var id = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (id is null || !IsValidSessionId(id)) continue;
            var properties = loginctl($"show-session {id} -p User -p Class -p Type -p Active -p Remote -p Seat")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim().Split('=', 2))
                .Where(p => p.Length == 2)
                .ToDictionary(p => p[0], p => p[1]);
            if (properties.GetValueOrDefault("Class") != "user") continue;
            var type = properties.GetValueOrDefault("Type");
            if (type != "wayland" && type != "x11") continue;
            if (!uint.TryParse(properties.GetValueOrDefault("User"), out var uid) || uid == 0) continue;
            desktops.Add((uid, type == "wayland" && properties.GetValueOrDefault("Active") == "yes"
                && ((properties.GetValueOrDefault("Remote") == "yes" && properties.GetValueOrDefault("Seat") == "")
                    || (properties.GetValueOrDefault("Remote") == "no" && properties.GetValueOrDefault("Seat") == "seat0"))));
        }
        var candidates = desktops.Where(d => d.Candidate).ToArray();
        if (candidates.Length != 1 || desktops.Count(d => d.User == candidates[0].User) != 1)
            throw new InvalidOperationException("No unique active Wayland desktop for seat0. Start Quick Support from the intended desktop.");
        return candidates[0].User;
    }
}
