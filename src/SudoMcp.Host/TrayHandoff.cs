using SudoMcp.Shared;

namespace SudoMcp.Host;

// Only the installed tray being retired can leave a one-use handoff. A cold
// start, an ordinary tray restart and a different login never enable pass mode.
internal sealed class TrayHandoff
{
    TrayTransfer? saved;
    long deadline;
    string? target;

    public AdminResponse Exchange(AdminRequest request, string executable)
    {
        var current = Releases.Current;
        var denied = new AdminResponse { Ok = false, Error = AdminNames.Forbidden };
        if (request.Op == AdminOp.LeaveTray)
        {
            if (request.Id == current || request.Tray?.Automatic is not { Length: <= Names.MaxJobs } ids ||
                ids.Any(id => id is null || id.Length != 32 || !id.All(Uri.IsHexDigit)) ||
                !Releases.Same(executable, Releases.Entry(request.Id, AdminNames.Tray))) return denied;
            saved = request.Tray;
            target = current;
            deadline = Environment.TickCount64 + 30000;
            return new() { Ready = true };
        }
        if (request.Op != AdminOp.JoinTray || !Releases.Same(executable, Releases.Entry(current, AdminNames.Tray))) return denied;
        var state = target == current && Environment.TickCount64 <= deadline ? saved : null;
        saved = null;
        return new() { Ready = true, Tray = state };
    }
}
