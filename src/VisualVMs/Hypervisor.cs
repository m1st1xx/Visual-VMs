using System.Windows;

namespace VisualVMs;

/// <summary>Adapter edits on one VM: KvFile (.vmx text) or VboxNics (collects modifyvm arguments).</summary>
public interface INics
{
    List<Nic> Nics();
    int AddNic(string type, string? net = null);
    void RemoveNic(int n);
}

/// <summary>Guest-reported addresses. IpByMac keys are Topology.NormMac values; SingleIp is VMware's one address per VM.</summary>
public record GuestNet(string? Note, string? SingleIp, Dictionary<string, string> IpByMac);

/// <summary>Everything MainWindow asks of a platform. VM ids: VMware = full vmx path, VirtualBox = UUID.</summary>
public interface IHypervisor
{
    string Title { get; }
    bool Installed { get; }
    string NicName(int index);
    string SegmentWord { get; }
    bool GuiRunning { get; }
    /// <summary>Fills Name, Nics, Missing (VirtualBox also Vmx). Returns error text or null.</summary>
    Task<string?> Read(VmNode vm);
    /// <summary>Segment key (pvnID / intnet name) -> display name.</summary>
    Task<Dictionary<string, string>> Segments(IEnumerable<VmNode> canvas);
    /// <summary>Returns the segment key for <paramref name="name"/>, creating it if the platform needs that.</summary>
    string EnsureSegment(string name, out bool wrote);
    Task<HashSet<string>> ListRunning();
    Task Start(VmNode vm);
    /// <summary>Soft stop; if it fails, asks before a hard power-off. Returns false if the user said No.</summary>
    Task<bool> StopSoftThenHard(VmNode vm);
    /// <summary>Returns a status-bar note or null.</summary>
    Task<string?> OpenConsole(VmNode vm, bool running);
    /// <summary>Returns why a leftover could not be cleaned up, or null.</summary>
    Task<string?> DeleteVm(VmNode vm);
    Task<string> DefaultVmPath();
    Task<VmNode> CreateVm(CreateVmRequest r);
    Task<List<(string Name, string Id)>> ReadInventory();
    VmNode NewNode(string id);
    /// <summary>Applies edits to several VMs at once (all or nothing), powering off running VMs first. Returns false if the user cancelled.</summary>
    Task<bool> ApplyAsync(List<(VmNode Vm, Action<INics> Edit)> edits);
    Task<GuestNet> GuestIps(VmNode vm);

    static bool ConfirmStop(IEnumerable<string> names) =>
        MessageBox.Show($"ВМ включена: {string.Join(", ", names)}. Выключить (мягко, при неудаче — принудительно) и применить?",
            "Visual VMs", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    static bool AskHard(string name, string reason) =>
        MessageBox.Show($"{name}: {reason}. Выключить принудительно?",
            "Visual VMs", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;
}
