using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace VisualVMs;

/// <summary>All talking to VirtualBox, through VBoxManage only (VMs keyed by UUID). Success is judged by exit code:
/// VBoxManage prints progress to stderr even when it works.</summary>
public class Vbox : IHypervisor
{
    public static readonly string Dir =
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Oracle\VirtualBox", "InstallDir", null) is string { Length: > 0 } p
            ? p : @"C:\Program Files\Oracle\VirtualBox\";
    static string Manage => Path.Combine(Dir, "VBoxManage.exe");
    static string VmExe => Path.Combine(Dir, "VirtualBoxVM.exe");
    static string GuiExe => Path.Combine(Dir, "VirtualBox.exe");

    public string Title => "VirtualBox";
    public bool Installed => File.Exists(Manage);
    public string NicName(int index) => $"Адаптер {index}";
    public string SegmentWord => "Внутренняя сеть";
    public bool GuiRunning => false;

    static async Task<string> M(int timeoutMs, params string[] args)
    {
        var r = await Vmware.Run(Manage, args, timeoutMs);
        if (!r.Ok && r.Out.Contains("already locked", StringComparison.OrdinalIgnoreCase))
            r.Out += "\n\nЗакройте окно этой ВМ / её настроек в VirtualBox и повторите.";
        Vmware.Check(r);
        return r.Out;
    }

    static async Task<Dictionary<string, string>> Info(string uuid) => ParseInfo(await M(30000, "showvminfo", uuid, "--machinereadable"));

    // ---- pure parsers ----

    /// <summary>showvminfo --machinereadable: key="quoted \\ escaped" or key=bare; first duplicate wins.</summary>
    public static Dictionary<string, string> ParseInfo(string text)
    {
        var map = new Dictionary<string, string>();
        foreach (var line in text.Split('\n'))
        {
            var m = Regex.Match(line.TrimEnd('\r'), @"^""?([^""=]+)""?=(.*)$");
            if (!m.Success) continue;
            var v = m.Groups[2].Value;
            if (v.Length >= 2 && v[0] == '"' && v[^1] == '"')
                v = Regex.Replace(v[1..^1], @"\\(.)", x => x.Groups[1].Value == "n" ? "\n" : x.Groups[1].Value);
            map.TryAdd(m.Groups[1].Value, v);
        }
        return map;
    }

    public static List<Nic> ParseNics(Dictionary<string, string> info)
    {
        var list = new List<Nic>();
        foreach (var i in Slots(info))
        {
            string? G(string key) => info.GetValueOrDefault(key + i);
            var t = info[$"nic{i}"];
            (string? type, string? net) = t switch
            {
                "none" => (null, null),
                "intnet" => ("pvn", G("intnet")),
                "nat" => ("nat", null),
                "natnetwork" => ("natnetwork", G("nat-network")),
                "bridged" => ("bridged", G("bridgeadapter")),
                "hostonly" or "hostonlynet" => ("hostonly", G("hostonlyadapter")),
                "null" => ("null", null),
                _ => (t, null),
            };
            if (type != null) list.Add(new Nic(i, type, net, G("macaddress"), G("cableconnected") != "off"));
        }
        return list;
    }

    /// <summary>Adapter slot numbers (keys exactly nicN), ascending.</summary>
    public static IEnumerable<int> Slots(Dictionary<string, string> info) =>
        info.Keys.Select(k => Regex.Match(k, @"^nic(\d+)$")).Where(m => m.Success && int.TryParse(m.Groups[1].Value, out _))
            .Select(m => int.Parse(m.Groups[1].Value)).Order();

    /// <summary>list runningvms → lower-case UUIDs.</summary>
    public static HashSet<string> ParseRunning(string text) =>
        Regex.Matches(text, @"\{([0-9a-fA-F-]{36})\}\s*$", RegexOptions.Multiline).Select(m => m.Groups[1].Value.ToLowerInvariant()).ToHashSet();

    /// <summary>list vms → (name, lower-case UUID); inaccessible VMs skipped.</summary>
    public static List<(string Name, string Id)> ParseVms(string text) =>
        Regex.Matches(text, @"^""(.*)"" \{([0-9a-fA-F-]{36})\}\r?$", RegexOptions.Multiline)
             .Where(m => m.Groups[1].Value != "<inaccessible>")
             .Select(m => (m.Groups[1].Value, m.Groups[2].Value.ToLowerInvariant())).ToList();

    /// <summary>createvm --register → (UUID, settings file); nulls if not found.</summary>
    public static (string? Uuid, string? Settings) ParseCreate(string text)
    {
        var u = Regex.Match(text, @"^UUID:\s*(\S+)", RegexOptions.Multiline);
        var s = Regex.Match(text, @"^Settings file:\s*'(.+)'", RegexOptions.Multiline);
        return (u.Success && Guid.TryParse(u.Groups[1].Value, out var g) ? g.ToString() : null, s.Success ? s.Groups[1].Value : null);
    }

    /// <summary>guestproperty enumerate, both the old "Name: k, value: v, timestamp:" and the 7.x "/k = 'v' @ …" formats.</summary>
    public static GuestNet ParseGuestProps(string text)
    {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var m = Regex.Match(line, @"^Name: (?<k>[^,]+), value: (?<v>.*?), timestamp:");
            if (!m.Success) m = Regex.Match(line, @"^\s*(?<k>/\S+)\s*=\s*'(?<v>.*?)'");
            if (m.Success) props.TryAdd(m.Groups["k"].Value, m.Groups["v"].Value);
        }
        var ips = new Dictionary<string, string>();
        foreach (var k in props.Keys)
        {
            var m = Regex.Match(k, @"^/VirtualBox/GuestInfo/Net/(\d+)/MAC$", RegexOptions.IgnoreCase);
            if (m.Success && Topology.NormMac(props[k]) is { } mac && props.TryGetValue($"/VirtualBox/GuestInfo/Net/{m.Groups[1].Value}/V4/IP", out var ip))
                ips[mac] = ip;
        }
        var note = !props.ContainsKey("/VirtualBox/GuestAdd/Version") ? "нет Guest Additions"
            : ips.Count == 0 ? "Guest Additions ещё не сообщили адреса" : null;
        return new(note, null, ips);
    }

    /// <summary>Internal network name safe to pass to modifyvm and to keep in a scheme.</summary>
    public static bool IsIntnetName(string? s) =>
        !string.IsNullOrWhiteSpace(s) && s.Length <= 100 && s[0] != '-' && KvFile.IsSafeValue(s) && !s.Any(char.IsControl);

    /// <summary>Only in case some version's showvminfo succeeds for an inaccessible VM: VirtualBox 7.2.22 fails it instead
    /// (E_ACCESSDENIED, empty stdout), which Read tells apart with <see cref="ListedName"/>.</summary>
    public static bool Inaccessible(Dictionary<string, string> info) =>
        info.GetValueOrDefault("name") == "<inaccessible>" || info.GetValueOrDefault("accessible") == "no";

    /// <summary>The name `list vms` shows for <paramref name="uuid"/> ("&lt;inaccessible&gt;" when its files are gone), or null if it is not registered.</summary>
    public static string? ListedName(string listVms, string uuid) =>
        Regex.Match(listVms, $@"^""(.*)"" \{{{Regex.Escape(uuid)}\}}\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase) is { Success: true } m ? m.Groups[1].Value : null;

    public static bool IsSaved(Dictionary<string, string> info) => info.GetValueOrDefault("VMState") is "saved" or "aborted-saved";

    /// <summary>VirtualBox rewrites a machine folder/file name outside this set (sanitiseMachineFilename), so such names are refused.</summary>
    public static string? Validate(CreateVmRequest r, string root) =>
        r.Name.Length > 0 && (r.Name[0] is '.' or '-' || !r.Name.All(c => c is ' ' or '(' or ')' or '-' or '.' or '_' or (>= '0' and <= '9')
                                                                          or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '\u00A0' and <= '\uD7AF')))
            ? "Для VirtualBox имя может содержать только буквы, цифры, пробел, ( ) - . _ и не может начинаться с . или -"
            : Vmware.Validate(r, root);

    /// <summary>Create rollback: delete the VM folder only if createvm made it (it is not the pre-existing <paramref name="keep"/>)
    /// and no file is left in it after unregistervm --delete (empty subfolders such as Logs are fine).</summary>
    public static bool RollbackDeletes(string? dir, string? keep) =>
        dir != null && Directory.Exists(dir)
        && !(keep != null && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(keep)), StringComparison.OrdinalIgnoreCase))
        && !Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any();

    public static string? Blocker(Dictionary<string, string> info) =>
        IsSaved(info) ? "ВМ в сохранённом состоянии — запустите и выключите её в VirtualBox" : null;

    // ---- IHypervisor ----

    public async Task<string?> Read(VmNode vm)
    {
        if (vm.Name == "") vm.Name = Path.GetFileNameWithoutExtension(vm.Vmx) is { Length: > 0 } n ? n : vm.Uuid!;
        var r = await Vmware.Run(Manage, ["showvminfo", vm.Uuid!, "--machinereadable"]);
        var info = r.Ok ? ParseInfo(r.Out) : null;
        string? listed = null;
        if (info == null)
        {
            // an inaccessible VM fails showvminfo (E_ACCESSDENIED): only `list vms` tells it from a real error
            var list = await ListVms();
            listed = list.Ok ? ListedName(list.Out, vm.Uuid!) : "";
            if (listed is not (null or "<inaccessible>"))
                return $"{vm.Name}: {(r.Out.Length > 0 ? r.Out : "Команда завершилась с ошибкой")}";
        }
        if (info == null || Inaccessible(info))
        {
            // NICs cleared so no stale cables are drawn
            (vm.Missing, vm.Inaccessible, vm.Saved, vm.Nics) = (true, info != null || listed != null, false, new());
            return null;
        }
        (vm.Missing, vm.Inaccessible, vm.Saved) = (false, false, IsSaved(info));
        if (info.GetValueOrDefault("name") is { Length: > 0 } name) vm.Name = name;
        if (info.GetValueOrDefault("CfgFile") is { Length: > 0 } cfg) vm.Vmx = cfg;
        vm.Nics = ParseNics(info);
        return null;
    }

    Task<(bool Ok, string Out)>? vmsList;
    DateTime vmsListAt;

    /// <summary>`list vms`, shared by the parallel reads of one Resync (they all run on the UI thread).</summary>
    Task<(bool Ok, string Out)> ListVms()
    {
        if (vmsList == null || DateTime.Now - vmsListAt > TimeSpan.FromSeconds(5))
            (vmsList, vmsListAt) = (Vmware.Run(Manage, ["list", "vms"], 30000), DateTime.Now);
        return vmsList;
    }

    public async Task<Dictionary<string, string>> Segments(IEnumerable<VmNode> canvas)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(await M(30000, "list", "intnets"), @"^Name:\s*(.+?)\s*$", RegexOptions.Multiline))
            map.TryAdd(m.Groups[1].Value, m.Groups[1].Value);
        foreach (var n in canvas.SelectMany(v => v.Nics).Where(n => n.IsSegment)) map.TryAdd(n.Net!, n.Net!);
        return map;
    }

    public string EnsureSegment(string name, out bool wrote)
    {
        wrote = false; // an internal network exists as soon as an adapter uses it
        return name;
    }

    public async Task<HashSet<string>> ListRunning() => ParseRunning(await M(30000, "list", "runningvms"));

    public Task Start(VmNode vm) => M(120000, "startvm", vm.Uuid!, "--type", "headless");

    async Task<bool> WaitStopped(VmNode vm, int seconds)
    {
        for (int i = 0; i < seconds; i++)
        {
            if (!(await ListRunning()).Contains(vm.Id)) return true;
            await Task.Delay(1000);
        }
        return false;
    }

    async Task HardStop(VmNode vm)
    {
        // the guest may have finished shutting down while the user was answering
        if ((await ListRunning()).Contains(vm.Id)) await M(30000, "controlvm", vm.Uuid!, "poweroff");
        if (!await WaitStopped(vm, 30)) throw new InvalidOperationException($"ВМ не выключилась за 30 с: {vm.Name}");
    }

    public async Task<bool> StopSoftThenHard(VmNode vm)
    {
        // no Guest Additions check: the ACPI button works without them
        var soft = await Vmware.Run(Manage, ["controlvm", vm.Uuid!, "acpipowerbutton"], 10000);
        var failed = soft.Ok ? (await WaitStopped(vm, 60) ? null : "гостевая ОС ещё выключается (прошло 60 с)") : Vmware.SoftStopFailure(soft);
        if (failed != null)
        {
            if (!IHypervisor.AskHard(vm.Name, failed)) return false;
            await HardStop(vm);
        }
        await Task.Delay(2000); // the session unlocks a moment after the VM leaves the running list
        return true;
    }

    public async Task<string?> OpenConsole(VmNode vm, bool running)
    {
        if (!running)
        {
            await M(120000, "startvm", vm.Uuid!, "--type", "gui");
            return null;
        }
        if (File.Exists(VmExe))
        {
            var psi = new ProcessStartInfo(VmExe) { UseShellExecute = false };
            foreach (var a in new[] { "--startvm", vm.Uuid!, "--separate" }) psi.ArgumentList.Add(a);
            Process.Start(psi)?.Dispose();
            return null;
        }
        Process.Start(new ProcessStartInfo(GuiExe) { UseShellExecute = false })?.Dispose();
        return "Откройте ВМ: VirtualBox → Показать";
    }

    public async Task<string?> DeleteVm(VmNode vm)
    {
        if ((await ListRunning()).Contains(vm.Id))
        {
            await HardStop(vm);
            await Task.Delay(2000);
        }
        await M(120000, "unregistervm", vm.Uuid!, "--delete");
        return null;
    }

    public async Task<string> DefaultVmPath() =>
        Regex.Match(await M(30000, "list", "systemproperties"), @"^Default machine folder:\s*(.+?)\s*$", RegexOptions.Multiline) is { Success: true } m
            ? m.Groups[1].Value
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "VirtualBox VMs");

    public async Task<VmNode> CreateVm(CreateVmRequest r)
    {
        var root = await DefaultVmPath();
        if (Validate(r, root) is { } err) throw new InvalidOperationException(err);
        // our own UUID: the rollback never depends on parsing createvm output
        var uuid = Guid.NewGuid().ToString();
        var guess = Path.Combine(root, r.Name);
        bool existed = Directory.Exists(guess);
        string? dir = null, vdi = null;
        try
        {
            var settings = ParseCreate(await M(60000, "createvm", "--name", r.Name, "--ostype", r.GuestOs, "--register", "--uuid", uuid)).Settings;
            if (string.IsNullOrEmpty(settings)) settings = (await Info(uuid)).GetValueOrDefault("CfgFile");
            if (string.IsNullOrEmpty(settings)) throw new InvalidOperationException("VBoxManage не сообщил путь к файлу настроек новой ВМ");
            // the folder VirtualBox really used (DefaultVmPath may have fallen back to a different one)
            dir = Path.GetDirectoryName(settings)!;
            vdi = Path.Combine(dir, r.Name + ".vdi");
            var mod = new List<string>
            {
                "modifyvm", uuid, "--memory", r.RamMb.ToString(), "--cpus", r.Cpus.ToString(), "--ioapic", "on", "--vram", "128",
                "--graphicscontroller", r.GuestOs.StartsWith("Windows") ? "vboxsvga" : "vmsvga",
                "--boot1", "dvd", "--boot2", "disk", "--boot3", "none", "--boot4", "none", "--nic1", "nat", "--cable-connected1", "on",
            };
            if (r.GuestOs == "Windows11_64") mod.AddRange(["--firmware", "efi", "--tpm-type", "2.0"]);
            await M(60000, mod.ToArray());
            await M(120000, "createmedium", "disk", "--filename", vdi, "--size", (r.DiskGb * 1024).ToString(), "--format", "VDI");
            await M(30000, "storagectl", uuid, "--name", "SATA", "--add", "sata", "--controller", "IntelAhci", "--portcount", "2", "--bootable", "on");
            await M(30000, "storageattach", uuid, "--storagectl", "SATA", "--port", "0", "--device", "0", "--type", "hdd", "--medium", vdi);
            await M(30000, "storageattach", uuid, "--storagectl", "SATA", "--port", "1", "--device", "0", "--type", "dvddrive", "--medium", Path.GetFullPath(r.Iso));
            return new VmNode { Uuid = uuid, Vmx = settings };
        }
        catch
        {
            // best effort, the real error is what the user needs to see
            try
            {
                await Vmware.Run(Manage, ["unregistervm", uuid, "--delete"], 120000);
                if (vdi != null && File.Exists(vdi)) await Vmware.Run(Manage, ["closemedium", "disk", vdi, "--delete"], 60000);
                if (RollbackDeletes(dir, existed ? guess : null)) Directory.Delete(dir!, true);
                // unregistervm --delete also removes the empty folder that was there before
                if (existed) Directory.CreateDirectory(guess);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            throw;
        }
    }

    public async Task<List<(string Name, string Id)>> ReadInventory() => ParseVms(await M(30000, "list", "vms"));

    public VmNode NewNode(string id) => new() { Uuid = id };

    public async Task<bool> ApplyAsync(List<(VmNode Vm, Action<INics> Edit)> edits)
    {
        var vms = edits.Select(e => e.Vm).DistinctBy(v => v.Id).ToList();
        foreach (var vm in vms)
            if (Blocker(await Info(vm.Uuid!)) is { } err) throw new InvalidOperationException($"{vm.Name}: {err}");
        var running = await ListRunning();
        var on = vms.Where(v => running.Contains(v.Id)).ToList();
        if (on.Count > 0)
        {
            if (!IHypervisor.ConfirmStop(on.Select(v => v.Name))) return false;
            foreach (var vm in on)
                if (!await StopSoftThenHard(vm)) return false;
        }
        // edit everything in memory first so a failing edit (all slots taken) changes nothing
        var loaded = new List<(VmNode Vm, VboxNics Nics)>();
        foreach (var vm in vms) loaded.Add((vm, new VboxNics(await Info(vm.Uuid!))));
        foreach (var (vm, n) in loaded)
            foreach (var e in edits.Where(e => e.Vm.Id == vm.Id)) e.Edit(n);
        var done = new List<(VmNode Vm, VboxNics Nics)>();
        try
        {
            foreach (var (vm, n) in loaded.Where(x => x.Nics.Args.Count > 0))
            {
                await M(60000, ["modifyvm", vm.Uuid!, .. n.Args]);
                done.Add((vm, n));
            }
        }
        catch (Exception error)
        {
            // all-or-nothing: put back the VMs already changed
            var notRestored = new List<string>();
            foreach (var (vm, n) in done)
                try { if (!(await Vmware.Run(Manage, ["modifyvm", vm.Uuid!, .. n.Undo], 60000)).Ok) notRestored.Add(vm.Name); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { notRestored.Add(vm.Name); }
            if (notRestored.Count > 0)
                throw new InvalidOperationException($"{error.Message}\n\nНе удалось вернуть исходные настройки: {string.Join(", ", notRestored)}", error);
            throw;
        }
        return true;
    }

    public async Task<GuestNet> GuestIps(VmNode vm)
    {
        var r = await Vmware.Run(Manage, ["guestproperty", "enumerate", vm.Uuid!], 10000);
        return r.Ok ? ParseGuestProps(r.Out) : new(r.Out, null, new());
    }
}

/// <summary>Adapter edits on an in-memory copy of showvminfo values; collects modifyvm arguments and the arguments that undo them.</summary>
public class VboxNics : INics
{
    readonly Dictionary<string, string> info;
    readonly SortedDictionary<int, List<string>> undo = new();

    public List<string> Args { get; } = new();
    public List<string> Undo => undo.Values.SelectMany(x => x).ToList();

    public VboxNics(Dictionary<string, string> info) => this.info = new(info);

    public List<Nic> Nics() => Vbox.ParseNics(info);

    IEnumerable<int> Slots() => Vbox.Slots(info);

    /// <summary>Records how to restore slot <paramref name="s"/>, once, before its first change.</summary>
    void Touch(int s)
    {
        if (undo.ContainsKey(s)) return;
        var orig = info[$"nic{s}"];
        var u = new List<string> { $"--nic{s}", orig };
        if (orig == "intnet" && info.TryGetValue($"intnet{s}", out var net)) u.AddRange([$"--intnet{s}", net]);
        if (orig == "natnetwork" && info.TryGetValue($"nat-network{s}", out var nn)) u.AddRange([$"--nat-network{s}", nn]);
        // AddNic also sets cable and adapter type, so a "none" slot restores them too when they were known
        if (info.TryGetValue($"cableconnected{s}", out var c)) u.AddRange([$"--cable-connected{s}", c]);
        else if (orig != "none") u.AddRange([$"--cable-connected{s}", "on"]);
        if (info.TryGetValue($"nictype{s}", out var t)) u.AddRange([$"--nic-type{s}", t]);
        undo[s] = u;
    }

    public int AddNic(string type, string? net = null)
    {
        int s = Slots().FirstOrDefault(i => info[$"nic{i}"] == "none");
        if (s == 0) throw new InvalidOperationException("Все адаптеры ВМ заняты");
        var nicType = Slots().Where(i => info[$"nic{i}"] != "none").Select(i => info.GetValueOrDefault($"nictype{i}")).FirstOrDefault(t => !string.IsNullOrEmpty(t));
        Touch(s);
        if (type == "pvn")
        {
            Args.AddRange([$"--nic{s}", "intnet", $"--intnet{s}", net ?? throw new ArgumentNullException(nameof(net))]);
            (info[$"nic{s}"], info[$"intnet{s}"]) = ("intnet", net);
        }
        else
        {
            Args.AddRange([$"--nic{s}", type]);
            info[$"nic{s}"] = type;
        }
        Args.AddRange([$"--cable-connected{s}", "on"]);
        info[$"cableconnected{s}"] = "on";
        if (nicType != null)
        {
            Args.AddRange([$"--nic-type{s}", nicType]);
            info[$"nictype{s}"] = nicType;
        }
        return s;
    }

    public void RemoveNic(int n)
    {
        Touch(n);
        Args.AddRange([$"--nic{n}", "none"]);
        info[$"nic{n}"] = "none";
    }
}
