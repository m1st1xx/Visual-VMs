using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VisualVMs;

public enum Purpose { Router, Server, Client }

/// <summary>One scheme works with one hypervisor.</summary>
public enum Platform { Vmware, VirtualBox }

public record Pt(double X, double Y);

/// <summary>Index is the platform's own adapter number (VMware ethernet0..9, VirtualBox slot 1..N).
/// Net is the pvnID (VMware LAN segment) / internal network name (VirtualBox) / NAT network / bridge adapter.</summary>
public record Nic(int Index, string Type, string? Net, string? Mac = null, bool Connected = true)
{
    public bool IsCloud => Type is "nat" or "natnetwork";
    public bool IsSegment => Type == "pvn" && !string.IsNullOrEmpty(Net);
}

/// <summary>A VM on the canvas. X/Y is the node center.</summary>
public class VmNode
{
    /// <summary>VirtualBox only: the VM's UUID (VMware VMs are keyed by the vmx path).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Uuid { get; set; }
    /// <summary>VMware: the .vmx path. VirtualBox: the .vbox path, informational, refreshed on every read.</summary>
    public string Vmx { get; set; } = "";
    public Purpose Purpose { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    [JsonIgnore] public string Name { get; set; } = "";
    [JsonIgnore] public List<Nic> Nics { get; set; } = new();
    [JsonIgnore] public bool Missing { get; set; }
    /// <summary>VirtualBox: Missing because the VM is registered but its files are gone ("&lt;inaccessible&gt;").</summary>
    [JsonIgnore] public bool Inaccessible { get; set; }
    /// <summary>VirtualBox saved / aborted-saved state, as of the last read.</summary>
    [JsonIgnore] public bool Saved { get; set; }
    [JsonIgnore] public string Id => Uuid ?? Path.GetFullPath(Vmx);
}

public class HubNode
{
    public string Name { get; set; } = "";
    /// <summary>VMware: pvnID. VirtualBox: internal network name.</summary>
    public string PvnId { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    /// <summary>Created by Topology.Infer (not by the user): dropped once no adapter uses it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool Auto { get; set; }
}

public class Scheme
{
    public int Version { get; set; } = 1;
    public Platform Platform { get; set; }
    public Pt Internet { get; set; } = new(80, 80);
    public List<VmNode> Vms { get; set; } = new();
    public List<HubNode> Hubs { get; set; } = new();

    internal static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Writes to path.tmp, then moves over path so a crash never leaves a half-written file.</summary>
    public void Save(string path)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Opts));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>The file is untrusted: entries that would break the app or inject keys/arguments into vmx/preferences.ini/VBoxManage are dropped.</summary>
    public static Scheme Load(string path)
    {
        var s = JsonSerializer.Deserialize<Scheme>(File.ReadAllText(path), Opts) ?? throw new InvalidDataException("Пустой файл схемы");
        // the enum converter also accepts numbers
        if (!Enum.IsDefined(s.Platform)) throw new JsonException("Неизвестная платформа: " + s.Platform);
        bool vbox = s.Platform == Platform.VirtualBox;
        s.Internet ??= new(80, 80);
        s.Vms = (s.Vms ?? new()).Where(v => v != null && (vbox ? Guid.TryParse(v.Uuid, out _) : IsLocalFile(v.Vmx, ".vmx"))).ToList();
        foreach (var v in s.Vms)
        {
            v.Uuid = vbox ? Guid.Parse(v.Uuid!).ToString() : null;
            if (vbox && !IsLocalFile(v.Vmx, ".vbox")) v.Vmx = "";
        }
        s.Vms = s.Vms.DistinctBy(v => v.Id, StringComparer.OrdinalIgnoreCase).ToList();
        s.Hubs = (s.Hubs ?? new()).Where(h => h != null && !string.IsNullOrEmpty(h.Name) && KvFile.IsSafeValue(h.Name)
                                              && (vbox ? Vbox.IsIntnetName(h.PvnId) : KvFile.IsPvnId(h.PvnId))).ToList();
        return s;
    }

    // a leading \ or / covers UNC (\\server, //server) and device paths (\\?\, \??\)
    static bool IsLocalFile(string? p, string ext) =>
        !string.IsNullOrEmpty(p) && p.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Path.IsPathFullyQualified(p)
        && p[0] is not ('\\' or '/') && p.EndsWith(ext, StringComparison.OrdinalIgnoreCase);
}

/// <summary>View settings: %APPDATA%\VisualVMs\settings.json.</summary>
public record AppSettings(bool AdapterLabels = false)
{
    public static readonly string DefaultPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VisualVMs", "settings.json");

    /// <summary>Defaults on any error: a broken settings file must not stop the app.</summary>
    public static AppSettings Load(string? path = null)
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path ?? DefaultPath), Scheme.Opts) ?? new(); }
        catch { return new(); }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Scheme.Opts));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

public enum EdgeKind { Direct, Hub, Nat }

/// <summary>Ends = the NICs to remove when the edge is deleted.</summary>
public record Edge(EdgeKind Kind, string? PvnId, List<(VmNode Vm, int Nic)> Ends, HubNode? Hub);

public static class Topology
{
    public static string SegmentName(string pvnId, IReadOnlyDictionary<string, string> segments) =>
        segments.TryGetValue(pvnId, out var n) ? n : "Сегмент " + pvnId[..Math.Min(5, pvnId.Length)];

    /// <summary><paramref name="name"/>, or name-2, name-3… — the first one no existing segment uses (it may belong to another lab).</summary>
    public static string FreeSegmentName(string name, IReadOnlyDictionary<string, string> segments)
    {
        // shortcut: ignore-case here and in Infer although VirtualBox intnet names are case-sensitive; upgrade if labs rely on case
        var used = segments.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var free = name;
        for (int i = 2; used.Contains(free); i++) free = $"{name}-{i}";
        return free;
    }

    /// <summary>Builds edges from the VMs' NICs. Adds auto-created hubs to <paramref name="hubs"/>.</summary>
    public static List<Edge> Infer(List<VmNode> vms, List<HubNode> hubs, IReadOnlyDictionary<string, string> segments)
    {
        var edges = new List<Edge>();
        foreach (var vm in vms)
            foreach (var nic in vm.Nics.Where(n => n.IsCloud))
                edges.Add(new Edge(EdgeKind.Nat, null, new() { (vm, nic.Index) }, null));

        var groups = vms.SelectMany(vm => vm.Nics.Where(n => n.IsSegment).Select(n => (Vm: vm, Nic: n.Index, Pvn: n.Net!)))
                        .GroupBy(x => x.Pvn, StringComparer.OrdinalIgnoreCase);
        foreach (var g in groups)
        {
            var ends = g.ToList();
            bool Same(HubNode h) => h.PvnId.Equals(g.Key, StringComparison.OrdinalIgnoreCase);
            // only a user hub forces hub edges; an auto hub is re-decided every time (e.g. made while a peer was unreadable)
            var hub = hubs.FirstOrDefault(h => !h.Auto && Same(h));
            if (hub == null && ends.Count == 2 && ends[0].Vm != ends[1].Vm)
            {
                edges.Add(new Edge(EdgeKind.Direct, g.Key, ends.Select(e => (e.Vm, e.Nic)).ToList(), null));
                continue;
            }
            hub ??= hubs.FirstOrDefault(Same);
            if (hub == null)
            {
                var members = ends.Select(e => e.Vm).Distinct().ToList();
                hub = new HubNode { Name = SegmentName(g.Key, segments), PvnId = g.Key, X = members.Average(m => m.X) + 60, Y = members.Average(m => m.Y) + 60, Auto = true };
                hubs.Add(hub);
            }
            foreach (var e in ends) edges.Add(new Edge(EdgeKind.Hub, g.Key, new() { (e.Vm, e.Nic) }, hub));
        }
        return edges;
    }

    /// <summary>Removes auto-created hubs no edge goes to (call after Infer); user-made hubs stay. Does nothing while a VM is
    /// Missing: its adapters are unknown (a lab on an unplugged disk keeps its hubs). Returns true if any was removed.</summary>
    public static bool PruneAutoHubs(List<VmNode> vms, List<Edge> edges, List<HubNode> hubs) =>
        !vms.Any(v => v.Missing) && hubs.RemoveAll(h => h.Auto && !edges.Any(e => e.Hub == h)) > 0;

    /// <summary>12 upper-case hex digits without separators, or null if <paramref name="mac"/> is not a MAC.</summary>
    public static string? NormMac(string? mac)
    {
        var s = mac?.Replace(":", "").Replace("-", "").ToUpperInvariant();
        return s is { Length: 12 } && s.All(Uri.IsHexDigit) ? s : null;
    }

    public static string? FormatMac(string? mac) => NormMac(mac) is { } m ? string.Join(":", m.Chunk(2).Select(c => new string(c))) : null;

    /// <summary>Normalized MAC -> adapters sharing it (2+), across VMs and within one VM.</summary>
    public static Dictionary<string, List<(VmNode Vm, Nic Nic)>> DuplicateMacs(IEnumerable<VmNode> vms) =>
        vms.SelectMany(v => v.Nics.Select(n => (Vm: v, Nic: n)))
           .Where(x => NormMac(x.Nic.Mac) != null)
           .GroupBy(x => NormMac(x.Nic.Mac)!)
           .Where(g => g.Count() > 1)
           .ToDictionary(g => g.Key, g => g.ToList());
}
