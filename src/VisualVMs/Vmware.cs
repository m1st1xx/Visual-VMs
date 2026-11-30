using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace VisualVMs;

public record CreateVmRequest(string Name, string GuestOs, string Iso, int RamMb, int Cpus, int DiskGb, Purpose Purpose);

/// <summary>All talking to VMware Workstation: vmrun, vmware.exe, vdiskmanager, preferences.ini, inventory.vmls.</summary>
public class Vmware : IHypervisor
{
    public static readonly string Dir =
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\VMware, Inc.\VMware Workstation", "InstallPath", null) is string { Length: > 0 } p
            ? p : @"C:\Program Files\VMware\VMware Workstation\";
    static string Vmrun => Path.Combine(Dir, "vmrun.exe");
    static string VmwareExe => Path.Combine(Dir, "vmware.exe");
    static string VdiskManager => Path.Combine(Dir, "vmware-vdiskmanager.exe");
    static string AppData => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public static string PrefsPath => Path.Combine(AppData, "VMware", "preferences.ini");
    static string InventoryPath => Path.Combine(AppData, "VMware", "inventory.vmls");

    const string TimedOut = "Превышено время ожидания";

    public string Title => "VMware Workstation";
    public bool Installed => File.Exists(Vmrun);
    public string NicName(int index) => $"ethernet{index}";
    public string SegmentWord => "LAN-сегмент";

    public static async Task<(bool Ok, string Out)> Run(string exe, string[] args, int timeoutMs = 30000)
    {
        var psi = new ProcessStartInfo(exe)
        {
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await p.WaitForExitAsync(cts.Token);
            // a child (vmware-vmx, tray) may inherit the pipes and keep them open after vmrun exits
            await Task.WhenAll(stdout, stderr).WaitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            string Done(Task<string> t) => t.IsCompletedSuccessfully ? t.Result : "";
            // the command itself finished; only a child still holds the pipes
            if (p.HasExited) return (p.ExitCode == 0, (Done(stdout) + Done(stderr)).Trim());
            // not Kill(true): the process tree can contain a VM process
            try { p.Kill(); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            return (false, $"{TimedOut}: {Path.GetFileName(exe)} {string.Join(" ", args)}\n{Done(stdout)}{Done(stderr)}".Trim());
        }
        return (p.ExitCode == 0, (stdout.Result + stderr.Result).Trim());
    }

    internal static void Check((bool Ok, string Out) r)
    {
        if (!r.Ok) throw new InvalidOperationException(r.Out.Length > 0 ? r.Out : "Команда завершилась с ошибкой");
    }

    static string Full(string path) => Path.GetFullPath(path);

    public Task<string?> Read(VmNode vm)
    {
        vm.Missing = !File.Exists(vm.Vmx);
        vm.Name = Path.GetFileNameWithoutExtension(vm.Vmx);
        vm.Nics = new();
        if (vm.Missing) return Task.FromResult<string?>(null);
        try
        {
            var k = KvFile.Load(vm.Vmx);
            vm.Name = DisplayName(vm.Vmx, k);
            vm.Nics = k.Nics();
            return Task.FromResult<string?>(null);
        }
        catch (Exception ex) { return Task.FromResult<string?>($"{vm.Name}: {ex.Message}"); }
    }

    public async Task<HashSet<string>> ListRunning()
    {
        var r = await Run(Vmrun, ["-T", "ws", "list"]);
        Check(r);
        return r.Out.Split('\n').Skip(1).Select(l => l.Trim()).Where(l => l.Length > 0)
                .Select(Full).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task Start(VmNode vm) => Check(await Run(Vmrun, ["-T", "ws", "start", vm.Vmx, "nogui"], 120000));

    public async Task<bool> StopSoftThenHard(VmNode vm)
    {
        var vmx = vm.Vmx;
        // without running Tools a soft stop only waits out its whole timeout
        var tools = await Run(Vmrun, ["-T", "ws", "checkToolsState", vmx], 10000);
        var failed = !tools.Out.Equals("running", StringComparison.OrdinalIgnoreCase)
            ? "VMware Tools не запущены — мягкое выключение невозможно"
            : SoftStopFailure(await Run(Vmrun, ["-T", "ws", "stop", vmx, "soft"], 60000));
        if (failed != null)
        {
            if (!IHypervisor.AskHard(vm.Name, failed)) return false;
            Check(await Run(Vmrun, ["-T", "ws", "stop", vmx, "hard"]));
        }
        await WaitStopped(vmx);
        return true;
    }

    /// <summary>Why a soft stop did not work, or null if it did.</summary>
    public static string? SoftStopFailure((bool Ok, string Out) soft) =>
        soft.Ok ? null
        : soft.Out.StartsWith(TimedOut) ? "гостевая ОС ещё выключается (прошло 60 с)"
        : "мягкое выключение не удалось" + (soft.Out.Length > 0 ? ": " + soft.Out : "");

    async Task WaitStopped(string vmx)
    {
        for (int i = 0; i < 30; i++)
        {
            if (!(await ListRunning()).Contains(Full(vmx))) { await Task.Delay(2000); return; }
            await Task.Delay(1000);
        }
        throw new InvalidOperationException($"ВМ не выключилась за 30 с: {vmx}");
    }

    /// <summary>Deletes the VM files, our backup, the folder if left empty, and the library entry.
    /// Returns why the library entry could not be removed, or null.</summary>
    public async Task<string?> DeleteVm(VmNode node)
    {
        var vmx = node.Vmx;
        if ((await ListRunning()).Contains(Full(vmx)))
        {
            Check(await Run(Vmrun, ["-T", "ws", "stop", vmx, "hard"]));
            await WaitStopped(vmx);
        }
        Check(await Run(Vmrun, ["-T", "ws", "deleteVM", vmx], 120000));
        // the VM is gone already: leftovers must not turn this into a failure
        try
        {
            File.Delete(vmx + ".vvm.bak");
            var dir = Path.GetDirectoryName(Full(vmx))!;
            // only the VM's own folder (named like the vmx), never recursive
            if (Path.GetFileName(dir).Equals(Path.GetFileNameWithoutExtension(vmx), StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (GuiRunning) return "VMware открыт"; // it keeps the library in memory and would write the entry back
        try { EditFile(InventoryPath, k => k.RemoveVmListEntry(Full(vmx)), createIfMissing: false); }
        catch (Exception ex) { return ex.Message; }
        return null;
    }

    static void Launch(params string[] args)
    {
        var psi = new ProcessStartInfo(VmwareExe) { UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process.Start(psi)?.Dispose();
    }

    // no -x: that would also power the VM on
    public Task<string?> OpenConsole(VmNode vm, bool running)
    {
        Launch(vm.Vmx);
        return Task.FromResult<string?>(null);
    }

    public bool GuiRunning => Process.GetProcessesByName("vmware").Length > 0;

    public async Task<GuestNet> GuestIps(VmNode vm)
    {
        var r = await Run(Vmrun, ["-T", "ws", "getGuestIPAddress", vm.Vmx], 10000);
        return r.Ok ? new(null, r.Out.Trim(), new())
            : new(r.Out.Contains("Tools", StringComparison.OrdinalIgnoreCase) || r.Out.Length == 0 ? "нет VMware Tools" : r.Out, null, new());
    }

    public VmNode NewNode(string id) => new() { Vmx = id };

    // ---- preferences.ini / inventory ----

    static KvFile? LoadPrefs() => File.Exists(PrefsPath) ? KvFile.Load(PrefsPath) : null;

    public Task<Dictionary<string, string>> Segments(IEnumerable<VmNode> canvas) =>
        Task.FromResult(LoadPrefs()?.Segments() ?? new(StringComparer.OrdinalIgnoreCase));

    static string VmFolder() =>
        LoadPrefs()?.Get("prefvmx.defaultVMPath") is { Length: > 0 } p ? p
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "Virtual Machines");

    public Task<string> DefaultVmPath() => Task.FromResult(VmFolder());

    /// <summary>Copies path to path.vvm.bak once (keeps the pre-app original), then saves.</summary>
    static void SaveWithBackup(string path, KvFile k)
    {
        if (File.Exists(path) && !File.Exists(path + ".vvm.bak")) File.Copy(path, path + ".vvm.bak");
        k.Save(path);
    }

    static bool EditFile(string path, Func<KvFile, bool> edit, bool createIfMissing = true)
    {
        if (!createIfMissing && !File.Exists(path)) return false;
        var k = File.Exists(path) ? KvFile.Load(path) : new KvFile(".encoding = \"UTF-8\"\n");
        if (!edit(k)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        SaveWithBackup(path, k);
        return true;
    }

    static bool EditPrefs(Func<KvFile, bool> edit) => EditFile(PrefsPath, edit);

    /// <summary>Returns the pvnID of the named LAN segment, creating it in preferences.ini if needed.</summary>
    public string EnsureSegment(string name, out bool wrote)
    {
        string id = "";
        wrote = EditPrefs(k => k.EnsureSegment(name, out id));
        return id;
    }

    public bool EnsureSegment(string name, string pvnId) => EditPrefs(k => k.EnsureSegment(name, pvnId));

    public Task<List<(string Name, string Id)>> ReadInventory()
    {
        var list = new List<(string, string)>();
        if (!File.Exists(InventoryPath)) return Task.FromResult(list);
        var k = KvFile.Load(InventoryPath);
        foreach (var key in k.Keys)
        {
            var m = Regex.Match(key, @"^(vmlist\d+)\.config$", RegexOptions.IgnoreCase);
            if (!m.Success || k.Get(key) is not { Length: > 0 } vmx || !vmx.EndsWith(".vmx", StringComparison.OrdinalIgnoreCase) || !File.Exists(vmx)) continue;
            list.Add((k.Get(m.Groups[1].Value + ".DisplayName") is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(vmx), Full(vmx)));
        }
        return Task.FromResult(list);
    }

    // ---- VM files ----

    public static string? EditBlocker(string vmx, KvFile k)
    {
        if (!string.IsNullOrEmpty(k.Get("checkpoint.vmState")) || Directory.GetFiles(Path.GetDirectoryName(Full(vmx))!, "*.vmss").Length > 0)
            return "ВМ приостановлена — включите и выключите её в VMware";
        if (k.Get("encryption.data") != null) return "ВМ зашифрована — сеть меняйте в VMware";
        if (!k.CanEdit) return "vmx не в UTF-8 — сеть меняйте в VMware";
        return null;
    }

    public static string DisplayName(string vmx, KvFile k) => k.Get("displayName") is { Length: > 0 } n ? n : Path.GetFileNameWithoutExtension(vmx);

    public async Task<bool> ApplyAsync(List<(VmNode Vm, Action<INics> Edit)> edits)
    {
        var vms = edits.Select(e => e.Vm).DistinctBy(v => v.Id, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var vm in vms)
        {
            var k = KvFile.Load(vm.Vmx);
            if (EditBlocker(vm.Vmx, k) is { } err) throw new InvalidOperationException($"{DisplayName(vm.Vmx, k)}: {err}");
        }
        var running = await ListRunning();
        var on = vms.Where(v => running.Contains(v.Id)).ToList();
        if (on.Count > 0)
        {
            if (!IHypervisor.ConfirmStop(on.Select(v => v.Name))) return false;
            foreach (var vm in on)
                if (!await StopSoftThenHard(vm)) return false;
        }
        // edit everything in memory first so a failing edit (e.g. 10 NICs) leaves all files untouched
        var loaded = vms.Select(v => (Vmx: Full(v.Vmx), Id: v.Id, Orig: File.ReadAllBytes(v.Vmx))).Select(x => (x.Vmx, x.Id, x.Orig, K: KvFile.Parse(x.Orig))).ToList();
        foreach (var (_, id, _, k) in loaded)
            foreach (var e in edits.Where(e => e.Vm.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) e.Edit(k);
        var saved = new List<(string Vmx, byte[] Orig)>();
        try
        {
            foreach (var (vmx, _, orig, k) in loaded)
            {
                SaveWithBackup(vmx, k);
                saved.Add((vmx, orig));
            }
        }
        catch (Exception error)
        {
            // all-or-nothing: put back the VMs already written
            var notRestored = new List<string>();
            foreach (var (vmx, orig) in saved)
                try { File.WriteAllBytes(vmx, orig); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notRestored.Add(vmx); }
            foreach (var (vmx, _, _, _) in loaded)
                try { File.Delete(vmx + ".tmp"); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (notRestored.Count > 0)
                throw new InvalidOperationException($"{error.Message}\n\nНе удалось вернуть исходный текст:{string.Join(", ", notRestored)}", error);
            throw;
        }
        return true;
    }

    public static string? Validate(CreateVmRequest r, string root)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return "Укажите имя";
        if (r.Name.IndexOfAny(Path.GetInvalidFileNameChars().Append('"').Append('|').ToArray()) >= 0 || r.Name.Trim() != r.Name || r.Name.EndsWith('.'))
            return "Имя содержит недопустимые символы";
        var dir = Path.Combine(root, r.Name);
        if (Directory.Exists(dir) && Directory.EnumerateFileSystemEntries(dir).Any()) return $"Папка уже существует и не пуста: {dir}";
        if (!File.Exists(r.Iso)) return "ISO-файл не найден";
        if (r.RamMb < 256 || r.RamMb % 4 != 0) return "ОЗУ: не меньше 256 МБ и кратно 4";
        if (r.Cpus is < 1 or > 64) return "Ядра: от 1 до 64";
        if (r.DiskGb is < 1 or > 2000) return "Диск: от 1 до 2000 ГБ";
        return null;
    }

    /// <summary>Creates folder, disk and vmx, then opens it in Workstation (which registers it).</summary>
    public async Task<VmNode> CreateVm(CreateVmRequest r)
    {
        var root = VmFolder();
        if (Validate(r, root) is { } err) throw new InvalidOperationException(err);
        var dir = Path.Combine(root, r.Name);
        bool existed = Directory.Exists(dir);
        Directory.CreateDirectory(dir);
        var vmx = Path.Combine(dir, r.Name + ".vmx");
        try
        {
            Check(await Run(VdiskManager, ["-c", "-s", $"{r.DiskGb}GB", "-a", "lsilogic", "-t", "1", Path.Combine(dir, r.Name + ".vmdk")], 120000));
            var k = new KvFile("");
            void S(string key, string value) => k.Set(key, value);
            S(".encoding", "UTF-8");
            S("config.version", "8");
            S("virtualHW.version", "22");
            S("displayName", r.Name);
            S("guestOS", r.GuestOs);
            S("numvcpus", r.Cpus.ToString());
            S("memsize", r.RamMb.ToString());
            S("pciBridge0.present", "TRUE");
            foreach (var b in new[] { 4, 5, 6, 7 })
            {
                S($"pciBridge{b}.present", "TRUE");
                S($"pciBridge{b}.virtualDev", "pcieRootPort");
                S($"pciBridge{b}.functions", "8");
            }
            S("sata0.present", "TRUE");
            S("sata0:0.present", "TRUE");
            S("sata0:0.fileName", r.Name + ".vmdk");
            S("sata0:1.present", "TRUE");
            S("sata0:1.deviceType", "cdrom-image");
            S("sata0:1.fileName", Full(r.Iso));
            S("sata0:1.startConnected", "TRUE");
            S("floppy0.present", "FALSE");
            S("usb.present", "TRUE");
            k.AddNic("nat");
            if (r.GuestOs == "windows11-64")
            {
                S("firmware", "efi");
                S("uefi.secureBoot.enabled", "TRUE");
                S("managedVM.autoAddVTPM", "software");
            }
            k.Save(vmx);
            Launch(vmx);
            return new VmNode { Vmx = vmx };
        }
        catch
        {
            // the folder was ours and empty before: put it back the way it was; a cleanup failure must not hide the real error
            try
            {
                Directory.Delete(dir, true);
                if (existed) Directory.CreateDirectory(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
