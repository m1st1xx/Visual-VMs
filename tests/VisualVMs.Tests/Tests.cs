using System.IO;
using System.Text.RegularExpressions;

namespace VisualVMs.Tests;

public class KvFileTests
{
    const string Vmx = ".encoding = \"UTF-8\"\r\n# comment line\r\ndisplayName = \"Router 1\"\r\n  guestOS   =   \"debian13-64\"  \r\n\r\nweird line without quotes\r\n";

    [Fact]
    public void RoundTripIsIdentical()
    {
        Assert.Equal(Vmx, new KvFile(Vmx).ToString());
        Assert.Equal("a = \"1\"\nb = \"2\"", new KvFile("a = \"1\"\nb = \"2\"").ToString());
    }

    [Fact]
    public void SetReplacesInPlaceOrAppends()
    {
        var f = new KvFile(Vmx);
        f.Set("DISPLAYNAME", "R2");
        f.Set("memsize", "2048");
        Assert.Equal(Vmx.Replace("displayName = \"Router 1\"", "displayName = \"R2\"") + "memsize = \"2048\"\r\n", f.ToString());
        Assert.Equal("debian13-64", f.Get("GUESTOS"));
        Assert.Null(f.Get("missing"));
    }

    [Fact]
    public void AppendKeepsLfEndings()
    {
        var f = new KvFile("a = \"1\"\n");
        f.Set("b", "2");
        Assert.Equal("a = \"1\"\nb = \"2\"\n", f.ToString());
    }

    [Fact]
    public void RemoveWhereUsesPrefix()
    {
        var f = new KvFile("ethernet1.present = \"TRUE\"\nethernet10.present = \"TRUE\"\nEthernet1.pvnID = \"x\"\n");
        f.RemoveWhere("ethernet1.");
        Assert.Equal("ethernet10.present = \"TRUE\"\n", f.ToString());
    }

    [Fact]
    public void NonUtf8EncodingRefusesEdits()
    {
        var f = new KvFile(".encoding = \"windows-1252\"\na = \"1\"\n");
        Assert.False(f.CanEdit);
        Assert.Equal("1", f.Get("a"));
        Assert.Throws<InvalidOperationException>(() => f.Set("a", "2"));
        Assert.Throws<InvalidOperationException>(() => f.RemoveWhere("a"));
        Assert.True(new KvFile(".encoding = \"utf-8\"\n").CanEdit);
        Assert.True(new KvFile("").CanEdit);
    }

    [Fact]
    public void NicsReadsPresentOnly()
    {
        var f = new KvFile(
            "ethernet0.present = \"TRUE\"\nethernet0.connectionType = \"NAT\"\n" +
            "ethernet1.present = \"FALSE\"\nethernet1.connectionType = \"pvn\"\n" +
            "ethernet2.present = \"true\"\nethernet2.connectionType = \"pvn\"\nethernet2.pvnID = \"aa\"\n" +
            "ethernet3.present = \"TRUE\"\n");
        Assert.Equal(new[] { new Nic(0, "nat", null), new Nic(2, "pvn", "aa"), new Nic(3, "bridged", null) }, f.Nics());
    }

    [Fact]
    public void AddNicFillsGapAndCopiesVirtualDev()
    {
        var f = new KvFile("guestOS = \"windows11-64\"\nethernet0.present = \"TRUE\"\nethernet0.virtualDev = \"vmxnet3\"\n" +
                           "ethernet1.present = \"FALSE\"\nethernet1.pciSlotNumber = \"33\"\nethernet2.present = \"TRUE\"\n");
        Assert.Equal(1, f.AddNic("pvn", "11 22"));
        Assert.Null(f.Get("ethernet1.pciSlotNumber"));
        Assert.Equal("TRUE", f.Get("ethernet1.present"));
        Assert.Equal("pvn", f.Get("ethernet1.connectionType"));
        Assert.Equal("11 22", f.Get("ethernet1.pvnID"));
        Assert.Equal("vmxnet3", f.Get("ethernet1.virtualDev"));
        Assert.Equal("generated", f.Get("ethernet1.addressType"));
        Assert.Equal(3, f.AddNic("nat"));
        Assert.Null(f.Get("ethernet3.pvnID"));
    }

    [Fact]
    public void AddNicDefaultsVirtualDevByGuest()
    {
        var w = new KvFile("guestOS = \"windows9-64\"\n");
        w.AddNic("nat");
        Assert.Equal("e1000e", w.Get("ethernet0.virtualDev"));
        var l = new KvFile("guestOS = \"ubuntu-64\"\n");
        l.AddNic("nat");
        Assert.Equal("e1000", l.Get("ethernet0.virtualDev"));
    }

    [Fact]
    public void AddNicThrowsAtTen()
    {
        var f = new KvFile("");
        for (int i = 0; i < 10; i++) f.AddNic("nat");
        Assert.Throws<InvalidOperationException>(() => f.AddNic("nat"));
        f.RemoveNic(4);
        Assert.Equal(4, f.AddNic("nat"));
    }

    [Fact]
    public void NewPvnIdFormat()
    {
        var id = KvFile.NewPvnId();
        Assert.Matches(new Regex("^([0-9a-f]{2} ){7}[0-9a-f]{2}-([0-9a-f]{2} ){7}[0-9a-f]{2}$"), id);
        Assert.NotEqual(id, KvFile.NewPvnId());
    }

    const string Prefs = "pref.namedPVNs0.name = \"lan1\"\npref.namedPVNs0.pvnID = \"id1\"\npref.namedPVNs.count = \"1\"\n";

    [Fact]
    public void EnsureSegmentExistingReturnsId()
    {
        var f = new KvFile(Prefs);
        Assert.False(f.EnsureSegment("LAN1", out var id));
        Assert.Equal("id1", id);
        Assert.Equal(Prefs, f.ToString());
        Assert.False(f.EnsureSegment("other", "id1"));
    }

    [Fact]
    public void EnsureSegmentNewAppendsAtCount()
    {
        var f = new KvFile(Prefs);
        Assert.True(f.EnsureSegment("lan2", out var id));
        Assert.Equal("lan2", f.Get("pref.namedPVNs1.name"));
        Assert.Equal(id, f.Get("pref.namedPVNs1.pvnID"));
        Assert.Equal("2", f.Get("pref.namedPVNs.count"));
        Assert.Equal("lan2", f.Segments()[id]);
    }

    [Fact]
    public void EnsureSegmentMissingCountStartsAtZero()
    {
        var f = new KvFile("");
        Assert.True(f.EnsureSegment("a", out var id));
        Assert.Equal(id, f.Get("pref.namedPVNs0.pvnID"));
        Assert.Equal("1", f.Get("pref.namedPVNs.count"));
    }

    [Fact]
    public void EnsureSegmentNonContiguousIndices()
    {
        var f = new KvFile(Prefs + "pref.namedPVNs3.name = \"lan3\"\npref.namedPVNs3.pvnID = \"id3\"\n");
        Assert.Equal(2, f.Segments().Count);
        Assert.True(f.EnsureSegment("known", "id9"));
        Assert.Equal("id9", f.Get("pref.namedPVNs4.pvnID"));
        Assert.Equal("5", f.Get("pref.namedPVNs.count"));
    }

    // QA: real-file round trip with a Cyrillic VM name (as created in the sandbox: "тест2")
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SaveLoadKeepsBomAndCyrillic(bool bom)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".vmx");
        try
        {
            File.WriteAllText(path, ".encoding = \"UTF-8\"\r\ndisplayName = \"тест2\"\r\n", new System.Text.UTF8Encoding(bom));
            var f = KvFile.Load(path);
            Assert.Equal("тест2", f.Get("displayName"));
            f.AddNic("pvn", "aa");
            f.Save(path);
            var bytes = File.ReadAllBytes(path);
            Assert.Equal(bom, bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
            Assert.Equal("тест2", KvFile.Load(path).Get("displayName"));
            Assert.Equal("aa", KvFile.Load(path).Get("ethernet0.pvnID"));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally { File.Delete(path); }
    }

    // QA: after a power cycle VMware appends ethernetN.pciSlotNumber / generatedAddress* far from the NIC block
    [Fact]
    public void RemoveNicDropsKeysVmwareAddedAtRuntime()
    {
        var f = new KvFile(
            "ethernet1.present = \"TRUE\"\r\nethernet1.connectionType = \"pvn\"\r\nethernet1.pvnID = \"p\"\r\n" +
            "usb.present = \"TRUE\"\r\n" +
            "ethernet1.pciSlotNumber = \"34\"\r\nethernet1.generatedAddress = \"00:0c:29:e5:d1:7a\"\r\nethernet1.generatedAddressOffset = \"10\"\r\n" +
            "ethernet10.present = \"TRUE\"\r\n");
        f.RemoveNic(1);
        Assert.Equal("usb.present = \"TRUE\"\r\nethernet10.present = \"TRUE\"\r\n", f.ToString());
    }

    // QA: preferences.ini as left by self-heal in the sandbox: gap at index 3, Cyrillic name at 2
    [Fact]
    public void SegmentsReadsGapsAndCyrillic()
    {
        var f = new KvFile(
            "pref.namedPVNs0.name = \"pre-direct\"\r\npref.namedPVNs0.pvnID = \"p0\"\r\npref.namedPVNs.count = \"5\"\r\n" +
            "pref.namedPVNs2.name = \"qa1-тест2\"\r\npref.namedPVNs2.pvnID = \"p2\"\r\n" +
            "pref.namedPVNs4.name = \"lan1\"\r\npref.namedPVNs4.pvnID = \"p4\"\r\n");
        var s = f.Segments();
        Assert.Equal(3, s.Count);
        Assert.Equal("qa1-тест2", s["P2"]);
        Assert.False(f.EnsureSegment("QA1-ТЕСТ2", out var id));
        Assert.Equal("p2", id);
        Assert.True(f.EnsureSegment("new", out _));
        Assert.Equal("new", f.Get("pref.namedPVNs5.name"));
        Assert.Equal("6", f.Get("pref.namedPVNs.count"));
    }

    // review #2: windows-1251 vmx without .encoding must not be rewritten with U+FFFD
    [Fact]
    public void InvalidUtf8BytesRefuseEdits()
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes("displayName = \"").Concat(new byte[] { 0xCF, 0xF0 }).Concat(System.Text.Encoding.ASCII.GetBytes("\"\nmemsize = \"1024\"\n")).ToArray();
        var f = KvFile.Parse(bytes);
        Assert.False(f.CanEdit);
        Assert.Equal("1024", f.Get("memsize"));
        Assert.Contains("UTF-8", Assert.Throws<InvalidOperationException>(() => f.Set("memsize", "2048")).Message);
        Assert.Throws<InvalidOperationException>(() => f.RemoveNic(0));
        Assert.True(KvFile.Parse(System.Text.Encoding.UTF8.GetBytes("displayName = \"тест\"\n")).CanEdit);
    }

    // review #3: values from an untrusted .vvm must not inject keys
    [Theory]
    [InlineData("a\" b = \"c")]
    [InlineData("a\nb = \"c\"")]
    [InlineData("a\r")]
    public void SetRejectsQuotesAndNewlines(string value)
    {
        var f = new KvFile("x = \"1\"\n");
        Assert.Throws<ArgumentException>(() => f.Set("x", value));
        Assert.Throws<ArgumentException>(() => f.EnsureSegment(value, out _));
        Assert.Equal("x = \"1\"\n", f.ToString());
    }

    // review #10: keys on LF lines inside a CRLF file are not merged; each line keeps its ending
    [Fact]
    public void MixedLineEndings()
    {
        const string text = "a = \"1\"\r\nb = \"2\"\nc = \"3\"\r\n";
        var f = new KvFile(text);
        Assert.Equal(text, f.ToString());
        Assert.Equal(("1", "2", "3"), (f.Get("a"), f.Get("b"), f.Get("c")));
        f.Set("b", "x");
        f.Set("a", "y");
        f.Set("d", "4");
        Assert.Equal("a = \"y\"\r\nb = \"x\"\nc = \"3\"\r\nd = \"4\"\r\n", f.ToString());
        f.RemoveWhere("c");
        Assert.Equal("a = \"y\"\r\nb = \"x\"\nd = \"4\"\r\n", f.ToString());
    }

    [Fact]
    public void AppendToCrlfFileWithoutTrailingNewline()
    {
        var f = new KvFile("a = \"1\"\r\nb = \"2\"");
        f.Set("c", "3");
        Assert.Equal("a = \"1\"\r\nb = \"2\"\r\nc = \"3\"", f.ToString());
        var g = new KvFile("a = \"1\"");
        g.RemoveWhere("a");
        g.Set("b", "2");
        Assert.Equal("b = \"2\"", g.ToString());
    }

    // sandbox B2: stale library entry after deleteVM
    [Fact]
    public void RemoveVmListEntryDropsOnlyThatEntry()
    {
        var f = new KvFile(
            ".encoding = \"UTF-8\"\r\n" +
            "vmlist1.config = \"E:\\VMs\\a\\a.vmx\"\r\nvmlist1.DisplayName = \"a\"\r\nvmlist1.ItemID = \"1\"\r\n" +
            "vmlist10.config = \"E:\\VMs\\b\\b.vmx\"\r\nvmlist10.DisplayName = \"b\"\r\n" +
            "index0.id = \"E:\\VMs\\a\\a.vmx\"\r\n");
        Assert.True(f.RemoveVmListEntry(@"e:\vms\A\A.vmx"));
        Assert.Equal(".encoding = \"UTF-8\"\r\nvmlist10.config = \"E:\\VMs\\b\\b.vmx\"\r\nvmlist10.DisplayName = \"b\"\r\nindex0.id = \"E:\\VMs\\a\\a.vmx\"\r\n", f.ToString());
        Assert.False(f.RemoveVmListEntry(@"E:\VMs\c\c.vmx"));
    }

    [Fact]
    public void IsPvnIdFormat()
    {
        Assert.True(KvFile.IsPvnId("52 AB 01 02 03 04 05 06-07 08 09 0a 0b 0c 0d 0e"));
        Assert.True(KvFile.IsPvnId(KvFile.NewPvnId()));
        Assert.False(KvFile.IsPvnId("p1"));
        Assert.False(KvFile.IsPvnId(null));
        Assert.False(KvFile.IsPvnId("52 ab 01 02 03 04 05 06-07 08 09 0a 0b 0c 0d 0e\""));
    }
}

public class TopologyTests
{
    static readonly Dictionary<string, string> Segs = new() { ["p1"] = "lan1" };
    const string Pvn = "52 ab 01 02 03 04 05 06-07 08 09 0a 0b 0c 0d 0e";

    // review #5: a same-named segment may belong to another lab
    [Fact]
    public void FreeSegmentNameSkipsUsedNames()
    {
        Assert.Equal("a-b", Topology.FreeSegmentName("a-b", Segs));
        var used = new Dictionary<string, string> { ["x"] = "A-B", ["y"] = "a-b-2", ["z"] = "a-b-4" };
        Assert.Equal("a-b-3", Topology.FreeSegmentName("a-b", used));
    }

    // review #3/#6: a bad .vvm must not crash the app or reach vmx/preferences.ini
    [Fact]
    public void SchemeLoadDropsInvalidEntries()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".vvm");
        try
        {
            File.WriteAllText(path, $$"""
                {"vms":[null,{"vmx":null},{"vmx":""},{"vmx":"C:\\ok\\ok.vmx"},{"vmx":"rel\\a.vmx"},{"vmx":"C:a.vmx"},{"vmx":"\\\\srv\\share\\a.vmx"},
                        {"vmx":"//srv/share/a.vmx"},{"vmx":"\\\\?\\C:\\a\\a.vmx"},{"vmx":"\\??\\C:\\a\\a.vmx"},{"vmx":"C:\\ok\\ok.txt"},{"vmx":"D:/ok/UP.VMX"}],
                 "hubs":[null,{"name":"lan","pvnId":null},{"name":"lan","pvnId":"p1"},{"name":"","pvnId":"{{Pvn}}"},
                         {"name":"a\"\nb","pvnId":"{{Pvn}}"},{"name":"good","pvnId":"{{Pvn.ToUpperInvariant()}}"},{"name":"x","pvnId":"{{Pvn}}\nk = \"v"}]}
                """);
            var s = Scheme.Load(path);
            Assert.Equal(new[] { @"C:\ok\ok.vmx", "D:/ok/UP.VMX" }, s.Vms.Select(v => v.Vmx));
            Assert.Equal("good", Assert.Single(s.Hubs).Name);
        }
        finally { File.Delete(path); }
    }

    static VmNode Vm(string name, params Nic[] nics) => new() { Vmx = name + ".vmx", Name = name, X = 100, Y = 100, Nics = nics.ToList() };

    [Fact]
    public void TwoVmsOneSegmentIsDirect()
    {
        var hubs = new List<HubNode>();
        var e = Topology.Infer(new() { Vm("a", new Nic(1, "pvn", "p1")), Vm("b", new Nic(0, "pvn", "P1")) }, hubs, Segs);
        var d = Assert.Single(e);
        Assert.Equal(EdgeKind.Direct, d.Kind);
        Assert.Equal(2, d.Ends.Count);
        Assert.Empty(hubs);
    }

    [Fact]
    public void ThreeVmsMakeAutoHub()
    {
        var hubs = new List<HubNode>();
        var e = Topology.Infer(new() { Vm("a", new Nic(0, "pvn", "p1")), Vm("b", new Nic(0, "pvn", "p1")), Vm("c", new Nic(0, "pvn", "p1")) }, hubs, Segs);
        var h = Assert.Single(hubs);
        Assert.Equal("lan1", h.Name);
        Assert.Equal(160, h.X);
        Assert.Equal(3, e.Count);
        Assert.All(e, x => { Assert.Equal(EdgeKind.Hub, x.Kind); Assert.Same(h, x.Hub); });
    }

    [Fact]
    public void SingleNicMakesHubWithFallbackName()
    {
        var hubs = new List<HubNode>();
        var e = Topology.Infer(new() { Vm("a", new Nic(0, "pvn", "abcdef 12")) }, hubs, Segs);
        Assert.Equal("Сегмент abcde", Assert.Single(hubs).Name);
        Assert.Equal(EdgeKind.Hub, Assert.Single(e).Kind);
    }

    [Fact]
    public void TwoNicsOnSameVmMakeHub()
    {
        var hubs = new List<HubNode>();
        var e = Topology.Infer(new() { Vm("a", new Nic(0, "pvn", "p1"), new Nic(1, "pvn", "p1")) }, hubs, Segs);
        Assert.Single(hubs);
        Assert.Equal(2, e.Count(x => x.Kind == EdgeKind.Hub));
    }

    [Fact]
    public void SchemeHubBeatsDirect()
    {
        var hubs = new List<HubNode> { new() { Name = "sw", PvnId = "p1" } };
        var e = Topology.Infer(new() { Vm("a", new Nic(0, "pvn", "p1")), Vm("b", new Nic(0, "pvn", "p1")) }, hubs, Segs);
        Assert.Equal(2, e.Count);
        Assert.All(e, x => Assert.Same(hubs[0], x.Hub));
        Assert.Single(hubs);
    }

    [Fact]
    public void NatNicIsNatEdgeAndBridgedIgnored()
    {
        var vm = Vm("a", new Nic(0, "nat", null), new Nic(1, "bridged", null));
        var e = Assert.Single(Topology.Infer(new() { vm }, new(), Segs));
        Assert.Equal(EdgeKind.Nat, e.Kind);
        Assert.Equal((vm, 0), Assert.Single(e.Ends));
    }

    [Fact]
    public void VmNotOnCanvasIgnored()
    {
        // only canvas VMs are passed in: the other end of a direct link is simply absent → single NIC → hub
        var hubs = new List<HubNode>();
        var e = Topology.Infer(new() { Vm("a", new Nic(0, "pvn", "p1")) }, hubs, Segs);
        Assert.Single(e);
        Assert.DoesNotContain(e, x => x.Kind == EdgeKind.Direct);
    }

    [Fact]
    public void HubWithoutNicsSurvives()
    {
        var hubs = new List<HubNode> { new() { Name = "empty", PvnId = "zz" } };
        Assert.Empty(Topology.Infer(new() { Vm("a") }, hubs, Segs));
        Assert.Single(hubs);
    }

    [Fact]
    public void EmptyAutoHubIsPrunedUserHubStays()
    {
        var hubs = new List<HubNode> { new() { Name = "user", PvnId = "u" } };
        var a = Vm("a", new Nic(0, "pvn", "p1"));
        Topology.Infer(new() { a }, hubs, Segs);
        Assert.True(hubs.Single(h => h.PvnId == "p1").Auto);
        var x = new List<VmNode> { Vm("x", new Nic(0, "pvn", "P1")) };
        Assert.False(Topology.PruneAutoHubs(x, Topology.Infer(x, hubs, Segs), hubs)); // still used (ignore-case)
        var gone = new List<VmNode> { Vm("a") };
        Assert.True(Topology.PruneAutoHubs(gone, Topology.Infer(gone, hubs, Segs), hubs));
        Assert.Equal("user", Assert.Single(hubs).Name);
        Assert.False(Topology.PruneAutoHubs(new(), new(), hubs));
    }

    // QA round 2: an auto hub made while the peer was unreadable must turn back into a direct cable
    [Fact]
    public void AutoHubIsReDecidedUserHubIsNot()
    {
        var a = Vm("a", new Nic(1, "pvn", "p1"));
        var b = Vm("b");
        var hubs = new List<HubNode>();
        Topology.Infer(new() { a, b }, hubs, Segs); // b unreadable: a alone on p1 -> auto hub
        var auto = Assert.Single(hubs);
        Assert.True(auto.Auto);
        b.Nics = new() { new Nic(2, "pvn", "p1") };
        var vms = new List<VmNode> { a, b };
        var e = Topology.Infer(vms, hubs, Segs);
        Assert.Equal(EdgeKind.Direct, Assert.Single(e).Kind);
        Assert.True(Topology.PruneAutoHubs(vms, e, hubs));
        Assert.Empty(hubs);

        // a third member reuses the existing auto hub (position kept) instead of making a new one
        hubs.Add(auto);
        auto.X = 7;
        var c = Vm("c", new Nic(0, "pvn", "p1"));
        e = Topology.Infer(new() { a, b, c }, hubs, Segs);
        Assert.All(e, x => Assert.Same(auto, x.Hub));
        Assert.Equal(7, Assert.Single(hubs).X);

        // a user hub still forces hub edges for two VMs
        var user = new List<HubNode> { new() { Name = "sw", PvnId = "p1" } };
        Assert.All(Topology.Infer(vms, user, Segs), x => Assert.Equal(EdgeKind.Hub, x.Kind));
    }

    // review: a lab on an unplugged disk must not lose its hub layout
    [Fact]
    public void NoPruneWhileAVmIsMissing()
    {
        var hubs = new List<HubNode> { new() { Name = "lan1", PvnId = "p1", Auto = true } };
        var vms = new List<VmNode> { Vm("a"), new() { Vmx = "gone.vmx", Missing = true } };
        Assert.False(Topology.PruneAutoHubs(vms, Topology.Infer(vms, hubs, Segs), hubs));
        Assert.Single(hubs);
        vms.RemoveAt(1);
        Assert.True(Topology.PruneAutoHubs(vms, Topology.Infer(vms, hubs, Segs), hubs));
    }

    [Fact]
    public void AdapterLabelKeepsClearOfNodesAndOtherLabels()
    {
        var size = new System.Windows.Size(40, 14);
        var a = new System.Windows.Rect(55, 76, 90, 64); // node box (icon + name) around (100, 100)
        var b = new System.Windows.Rect(255, 76, 90, 64); // around (300, 100)
        var boxes = new List<System.Windows.Rect> { a, b };
        var r = MainWindow.LabelSpot(new(100, 100), new(300, 100), size, boxes)!.Value;
        Assert.False(r.IntersectsWith(a) || r.IntersectsWith(b));
        Assert.Equal(100, r.Y + r.Height / 2); // on the cable
        Assert.InRange(r.Left, 145, 150); // just outside the node
        boxes.Add(r);
        var r2 = MainWindow.LabelSpot(new(100, 100), new(300, 100), size, boxes)!.Value;
        Assert.False(r2.IntersectsWith(r));
        Assert.True(r2.Left > r.Right);
        // short cable: no free spot between the boxes -> no label
        Assert.Null(MainWindow.LabelSpot(new(100, 100), new(200, 100), size, new[] { a, new System.Windows.Rect(155, 76, 90, 64) }));
        Assert.Null(MainWindow.LabelSpot(new(100, 100), new(100, 100), size, boxes));
    }

    [Fact]
    public void SchemeRoundTrip()
    {
        var s = new Scheme { Internet = new(10, 20) };
        s.Vms.Add(new VmNode { Vmx = @"C:\vm\a.vmx", Purpose = Purpose.Router, X = 1.5, Y = 2, Name = "ignored" });
        s.Hubs.Add(new HubNode { Name = "lan", PvnId = Pvn, X = 3, Y = 4 });
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".vvm");
        try
        {
            s.Save(path);
            var json = File.ReadAllText(path);
            Assert.Contains("\"purpose\": \"Router\"", json);
            Assert.DoesNotContain("ignored", json);
            var l = Scheme.Load(path);
            Assert.Equal(1, l.Version);
            Assert.Equal(new Pt(10, 20), l.Internet);
            var v = Assert.Single(l.Vms);
            Assert.Equal((@"C:\vm\a.vmx", Purpose.Router, 1.5, 2.0), (v.Vmx, v.Purpose, v.X, v.Y));
            var h = Assert.Single(l.Hubs);
            Assert.Equal(("lan", Pvn, 3.0, 4.0), (h.Name, h.PvnId, h.X, h.Y));
        }
        finally { File.Delete(path); }
    }

    // QA: hand-written scheme with only "vms" gets defaults; garbage JSON throws (the app shows it in a message box)
    [Fact]
    public void SchemeLoadMinimalAndInvalid()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".vvm");
        try
        {
            File.WriteAllText(path, "{\"vms\":[{\"vmx\":\"E:\\\\VMs\\\\ghost\\\\ghost.vmx\",\"purpose\":\"router\",\"x\":300,\"y\":300}]}");
            var s = Scheme.Load(path);
            Assert.Equal(new Pt(80, 80), s.Internet);
            Assert.Empty(s.Hubs);
            Assert.Equal(Purpose.Router, Assert.Single(s.Vms).Purpose);

            File.WriteAllText(path, "{ not json");
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => Scheme.Load(path));
            File.WriteAllText(path, "null");
            Assert.Throws<InvalidDataException>(() => Scheme.Load(path));
        }
        finally { File.Delete(path); }
    }
}

public class VmwareTests
{
    [Fact]
    public async Task RunReturnsOutput()
    {
        var r = await Vmware.Run("cmd.exe", ["/c", "echo hi"]);
        Assert.Equal((true, "hi"), r);
        Assert.False((await Vmware.Run("cmd.exe", ["/c", "exit 3"])).Ok);
    }

    // review #1: a child that inherits the pipes (like vmware-vmx) must not hang Run past its timeout
    [Fact]
    public async Task RunTimeoutCoversInheritedPipes()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Vmware.Run("cmd.exe", ["/c", "start", "/b", "ping", "-n", "8", "127.0.0.1"], 1500);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"took {sw.ElapsedMilliseconds} ms");
        Assert.True(r.Ok); // cmd itself exited 0: its result stands

        var hung = await Vmware.Run("cmd.exe", ["/c", "ping", "-n", "8", "127.0.0.1"], 1500);
        Assert.False(hung.Ok);
        Assert.Contains("Превышено время ожидания", hung.Out);
    }

    [Fact]
    public void SoftStopFailureMessage()
    {
        Assert.Null(Vmware.SoftStopFailure((true, "")));
        Assert.Contains("60 с", Vmware.SoftStopFailure((false, "Превышено время ожидания: vmrun.exe -T ws stop x soft")));
        Assert.Equal("мягкое выключение не удалось: Error: boom", Vmware.SoftStopFailure((false, "Error: boom")));
        Assert.Equal("мягкое выключение не удалось", Vmware.SoftStopFailure((false, "")));
    }

    [Fact]
    public void ValidateCreateRequest()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.Combine(root, "busy"));
        File.WriteAllText(Path.Combine(root, "busy", "x"), "");
        var iso = Path.Combine(root, "a.iso");
        File.WriteAllText(iso, "");
        try
        {
            var ok = new CreateVmRequest("r1", "debian13-64", iso, 2048, 2, 20, Purpose.Router);
            Assert.Null(Vmware.Validate(ok, root));
            Assert.NotNull(Vmware.Validate(ok with { Name = "" }, root));
            Assert.NotNull(Vmware.Validate(ok with { Name = "a|b" }, root));
            Assert.NotNull(Vmware.Validate(ok with { Name = "a\"b" }, root));
            Assert.NotNull(Vmware.Validate(ok with { Name = "a/b" }, root));
            Assert.NotNull(Vmware.Validate(ok with { Name = "busy" }, root));
            Assert.NotNull(Vmware.Validate(ok with { Iso = iso + "x" }, root));
            Assert.NotNull(Vmware.Validate(ok with { RamMb = 255 }, root));
            Assert.NotNull(Vmware.Validate(ok with { RamMb = 1026 }, root));
            Assert.NotNull(Vmware.Validate(ok with { Cpus = 0 }, root));
            Assert.NotNull(Vmware.Validate(ok with { Cpus = 65 }, root));
            Assert.NotNull(Vmware.Validate(ok with { DiskGb = 2001 }, root));
        }
        finally { Directory.Delete(root, true); }
    }
}

public class UiSmokeTests
{
    [Fact]
    public void MainWindowXamlAndIconsLoad()
    {
        Exception? error = null;
        // constructed only, never shown: Loaded (which talks to VMware) does not fire
        var t = new Thread(() =>
        {
            try
            {
                var w = new MainWindow();
                Assert.NotNull(w.Icon);
                foreach (var key in new[] { "Router", "Server", "Client", "Cloud" })
                    Assert.IsAssignableFrom<System.Windows.Media.Geometry>(w.FindResource(key));
                new CreateVmWindow(Platform.VirtualBox, Path.GetTempPath());
                new CreateVmWindow(Platform.Vmware, Path.GetTempPath());
                new AddVmsWindow(new() { ("a", @"C:\a\a.vmx") });
            }
            catch (Exception ex) { error = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        Assert.Null(error);
    }
}

public class VboxTests
{
    // sandbox: VirtualBox 7.2.22, profile "Администратор"
    const string Info =
        "name=\"probe1\"\r\n" +
        "CfgFile=\"C:\\\\Users\\\\Администратор\\\\VirtualBox VMs\\\\probe1\\\\probe1.vbox\"\r\n" +
        "VMState=\"running\"\r\nmemory=256\r\n" +
        "nic1=\"intnet\"\r\nintnet1=\"probe-seg\"\r\nmacaddress1=\"080027499E82\"\r\ncableconnected1=\"on\"\r\nnictype1=\"82540EM\"\r\n" +
        "nic2=\"nat\"\r\nmacaddress2=\"080027AAAAAA\"\r\ncableconnected2=\"on\"\r\nnictype2=\"82540EM\"\r\n" +
        "nic3=\"none\"\r\nnic4=\"none\"\r\nnic5=\"none\"\r\nnic6=\"none\"\r\nnic7=\"none\"\r\nnic8=\"none\"\r\n" +
        "firmware=\"EFI\"\r\ngraphicscontroller=\"vmsvga\"\r\n";

    [Fact]
    public void ParseInfoValues()
    {
        var i = Vbox.ParseInfo(Info + "name=\"dup\"\r\n\"SATA-0-0\"=\"C:\\\\a \\\"q\\\".vdi\"\r\ndesc=\"a\\nb\"\r\njunk line\r\n=nokey\r\n");
        Assert.Equal("probe1", i["name"]); // first duplicate wins
        Assert.Equal(@"C:\Users\Администратор\VirtualBox VMs\probe1\probe1.vbox", i["CfgFile"]);
        Assert.Equal("256", i["memory"]);
        Assert.Equal("C:\\a \"q\".vdi", i["SATA-0-0"]);
        Assert.Equal("a\nb", i["desc"]);
        Assert.False(i.ContainsKey("junk line"));
        Assert.DoesNotContain(i, kv => kv.Key == "" || kv.Value == "nokey");
    }

    [Fact]
    public void InaccessibleVm()
    {
        // fallback only: real VirtualBox 7.2.22 fails showvminfo for such a VM (E_ACCESSDENIED, empty stdout), see VboxListedName
        Assert.True(Vbox.Inaccessible(Vbox.ParseInfo("name=\"<inaccessible>\"\r\nUUID=\"1599ef0f-9c74-4611-9ec3-7da485cbbc04\"\r\n")));
        Assert.True(Vbox.Inaccessible(new() { ["accessible"] = "no" }));
        Assert.False(Vbox.Inaccessible(Vbox.ParseInfo(Info)));
    }

    // QA round 2 on VirtualBox 7.2.22: folder renamed + VBoxSVC restarted -> list vms shows "<inaccessible>" for that UUID
    [Fact]
    public void VboxListedName()
    {
        const string list = "\"lab 1\" {1599ef0f-9c74-4611-9ec3-7da485cbbc04}\r\n\"<inaccessible>\" {aaaaaaaa-0000-0000-0000-00000000000b}\r\n";
        Assert.Equal("<inaccessible>", Vbox.ListedName(list, "AAAAAAAA-0000-0000-0000-00000000000B"));
        Assert.Equal("lab 1", Vbox.ListedName(list, "1599ef0f-9c74-4611-9ec3-7da485cbbc04"));
        Assert.Null(Vbox.ListedName(list, "bbbbbbbb-0000-0000-0000-00000000000b")); // unregistered -> "не найдена"
        Assert.Null(Vbox.ListedName("", "1599ef0f-9c74-4611-9ec3-7da485cbbc04"));
    }

    [Fact]
    public void VboxNicsUndoOfNoneSlotRestoresCableAndType()
    {
        var n = new VboxNics(Vbox.ParseInfo("nic1=\"nat\"\nnictype1=\"virtio\"\nnic2=\"none\"\ncableconnected2=\"off\"\nnictype2=\"Am79C973\"\n"));
        Assert.Equal(2, n.AddNic("pvn", "lan"));
        Assert.Equal(new[] { "--nic2", "intnet", "--intnet2", "lan", "--cable-connected2", "on", "--nic-type2", "virtio" }, n.Args);
        Assert.Equal(new[] { "--nic2", "none", "--cable-connected2", "off", "--nic-type2", "Am79C973" }, n.Undo);
    }

    [Fact]
    public void VboxNicsUndoOfRealVbox7222NoneSlot()
    {
        // real VirtualBox 7.2.22 showvminfo: a "none" slot prints only nicN, no nictypeN / cableconnectedN
        var n = new VboxNics(Vbox.ParseInfo("macaddress1=\"0800273F7623\"\ncableconnected1=\"on\"\nnic1=\"nat\"\nnictype1=\"82540EM\"\nnic2=\"none\"\nnic3=\"none\"\n"));
        Assert.Equal(2, n.AddNic("pvn", "lab 1-Тест 2"));
        Assert.Equal(new[] { "--nic2", "intnet", "--intnet2", "lab 1-Тест 2", "--cable-connected2", "on", "--nic-type2", "82540EM" }, n.Args);
        // nothing else is known to restore: the slot goes back to none, its hidden type/cable stay as AddNic set them
        Assert.Equal(new[] { "--nic2", "none" }, n.Undo);
    }

    [Fact]
    public void VboxValidateRejectsNamesVirtualBoxRewrites()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(root);
        var iso = Path.Combine(root, "a.iso");
        File.WriteAllText(iso, "");
        try
        {
            var ok = new CreateVmRequest("Тест-ВМ (1) v1.2_a", "Debian_64", iso, 2048, 2, 20, Purpose.Router);
            Assert.Null(Vbox.Validate(ok, root));
            foreach (var bad in new[] { "PC#1", "a,b", "a+b", ".x", "-x", "a'b", "a😀" })
                Assert.Contains("Для VirtualBox", Vbox.Validate(ok with { Name = bad }, root));
            Assert.NotNull(Vbox.Validate(ok with { Name = "" }, root)); // the shared checks still run
            Assert.NotNull(Vbox.Validate(ok with { Iso = iso + "x" }, root));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CreateRollbackDeletesOnlyFolderWithoutFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var dir = Path.Combine(root, "vm");
        Directory.CreateDirectory(Path.Combine(dir, "Logs"));
        try
        {
            Assert.True(Vbox.RollbackDeletes(dir, null));
            Assert.False(Vbox.RollbackDeletes(dir, dir + "\\")); // existed before createvm
            Assert.True(Vbox.RollbackDeletes(dir, Path.Combine(root, "other")));
            File.WriteAllText(Path.Combine(dir, "Logs", "x.log"), "");
            Assert.False(Vbox.RollbackDeletes(dir, null));
            Assert.False(Vbox.RollbackDeletes(null, null));
            Assert.False(Vbox.RollbackDeletes(Path.Combine(root, "gone"), null));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void ParseNicsSandboxSample()
    {
        Assert.Equal(new[] { new Nic(1, "pvn", "probe-seg", "080027499E82", true), new Nic(2, "nat", null, "080027AAAAAA", true) },
            Vbox.ParseNics(Vbox.ParseInfo(Info)));
    }

    [Fact]
    public void ParseNicsAllKinds()
    {
        var i = Vbox.ParseInfo(
            "nictype1=\"82540EM\"\nnic1=\"natnetwork\"\nnat-network1=\"lab\"\n" +
            "nic2=\"bridged\"\nbridgeadapter2=\"Intel Ethernet\"\n" +
            "nic3=\"hostonly\"\nhostonlyadapter3=\"VirtualBox Host-Only Ethernet Adapter\"\nnic4=\"hostonlynet\"\n" +
            "nic5=\"null\"\nnic6=\"intnet\"\nintnet6=\"x\"\ncableconnected6=\"off\"\nnic7=\"generic\"\nnic12=\"nat\"\nnicspeed1=\"0\"\n");
        Assert.Equal(new[]
        {
            new Nic(1, "natnetwork", "lab"), new Nic(2, "bridged", "Intel Ethernet"), new Nic(3, "hostonly", "VirtualBox Host-Only Ethernet Adapter"),
            new Nic(4, "hostonly", null), new Nic(5, "null", null), new Nic(6, "pvn", "x", null, false), new Nic(7, "generic", null), new Nic(12, "nat", null),
        }, Vbox.ParseNics(i));
        Assert.True(new Nic(1, "natnetwork", "lab").IsCloud);
    }

    [Fact]
    public void VboxNicsAddUsesFirstFreeSlot()
    {
        var n = new VboxNics(Vbox.ParseInfo(Info));
        Assert.Equal(3, n.AddNic("pvn", "r1-r2"));
        Assert.Equal(4, n.AddNic("nat"));
        Assert.Equal(new[]
        {
            "--nic3", "intnet", "--intnet3", "r1-r2", "--cable-connected3", "on", "--nic-type3", "82540EM",
            "--nic4", "nat", "--cable-connected4", "on", "--nic-type4", "82540EM",
        }, n.Args);
        Assert.Equal(new[] { "--nic3", "none", "--nic4", "none" }, n.Undo);
        Assert.Contains(new Nic(3, "pvn", "r1-r2", null, true), n.Nics());
    }

    [Fact]
    public void VboxNicsWithoutEnabledAdapterSkipsNicType()
    {
        var n = new VboxNics(Vbox.ParseInfo("nic1=\"none\"\nnic2=\"none\"\nnictype1=\"Am79C973\"\n"));
        Assert.Equal(1, n.AddNic("nat"));
        Assert.Equal(new[] { "--nic1", "nat", "--cable-connected1", "on" }, n.Args);
        Assert.Equal(new[] { "--nic1", "none", "--nic-type1", "Am79C973" }, n.Undo);
    }

    [Fact]
    public void VboxNicsAllSlotsTakenThrows()
    {
        var n = new VboxNics(Vbox.ParseInfo("nic1=\"nat\"\nnic2=\"intnet\"\nintnet2=\"a\"\n"));
        Assert.Contains("заняты", Assert.Throws<InvalidOperationException>(() => n.AddNic("nat")).Message);
        Assert.Empty(n.Args);
    }

    [Fact]
    public void VboxNicsRemoveAndUndoTouchedOnce()
    {
        var n = new VboxNics(Vbox.ParseInfo(Info + "nic9=\"natnetwork\"\nnat-network9=\"lab\"\ncableconnected9=\"off\"\n"));
        n.RemoveNic(1);
        Assert.Equal(1, n.AddNic("pvn", "other")); // same slot again: still one undo entry
        n.RemoveNic(9);
        n.RemoveNic(2);
        Assert.Equal(new[] { "--nic1", "none", "--nic1", "intnet", "--intnet1", "other", "--cable-connected1", "on", "--nic-type1", "82540EM", "--nic9", "none", "--nic2", "none" }, n.Args);
        Assert.Equal(new[]
        {
            "--nic1", "intnet", "--intnet1", "probe-seg", "--cable-connected1", "on", "--nic-type1", "82540EM",
            "--nic2", "nat", "--cable-connected2", "on", "--nic-type2", "82540EM",
            "--nic9", "natnetwork", "--nat-network9", "lab", "--cable-connected9", "off",
        }, n.Undo);
    }

    [Fact]
    public void ParseListsAndCreate()
    {
        Assert.Equal(new[] { "1599ef0f-9c74-4611-9ec3-7da485cbbc04", "aaaaaaaa-0000-0000-0000-00000000000b" },
            Vbox.ParseRunning("\"probe1\" {1599EF0F-9c74-4611-9ec3-7da485cbbc04}\r\n\"x y\" {aaaaaaaa-0000-0000-0000-00000000000B}\r\n").Order());
        Assert.Empty(Vbox.ParseRunning(""));
        Assert.Equal(new[] { ("probe 1", "1599ef0f-9c74-4611-9ec3-7da485cbbc04") },
            Vbox.ParseVms("\"probe 1\" {1599EF0F-9C74-4611-9EC3-7DA485CBBC04}\r\n\"<inaccessible>\" {aaaaaaaa-0000-0000-0000-00000000000b}\r\n"));
        var (uuid, settings) = Vbox.ParseCreate(
            "Virtual machine 'тест' is created and registered.\r\nUUID: 1599EF0F-9c74-4611-9ec3-7da485cbbc04\r\n" +
            "Settings file: 'C:\\Users\\Администратор\\VirtualBox VMs\\тест\\тест.vbox'\r\n");
        Assert.Equal("1599ef0f-9c74-4611-9ec3-7da485cbbc04", uuid);
        Assert.Equal(@"C:\Users\Администратор\VirtualBox VMs\тест\тест.vbox", settings);
        Assert.Equal(((string?)null, (string?)null), Vbox.ParseCreate("garbage"));
    }

    [Fact]
    public void ParseGuestPropsBothFormats()
    {
        var old = Vbox.ParseGuestProps(
            "Name: /VirtualBox/GuestInfo/Net/0/V4/IP, value: 10.0.0.1, timestamp: 1, flags: \r\n" +
            "Name: /VirtualBox/GuestInfo/Net/0/MAC, value: 080027499E82, timestamp: 1, flags: \r\n" +
            "Name: /VirtualBox/GuestAdd/Version, value: 7.2.22, timestamp: 1, flags: \r\n");
        Assert.Null(old.Note);
        Assert.Equal("10.0.0.1", old.IpByMac["080027499E82"]);

        var v7 = Vbox.ParseGuestProps(
            "  /VirtualBox/GuestAdd/Version = '7.2.22' @ 2026-11-30T10:00:00.000Z\n" +
            "  /VirtualBox/GuestInfo/Net/1/MAC = '080027aaaaaa' @ 2026-11-30T10:00:00.000Z\n" +
            "  /VirtualBox/GuestInfo/Net/1/V4/IP = '192.168.1.5' @ 2026-11-30T10:00:00.000Z, TRANSIENT\n" +
            "  /VirtualBox/GuestInfo/Net/0/MAC = '080027bbbbbb' @ x\n");
        Assert.Equal(new Dictionary<string, string> { ["080027AAAAAA"] = "192.168.1.5" }, v7.IpByMac);

        Assert.Equal("нет Guest Additions", Vbox.ParseGuestProps("No properties found.").Note);
        Assert.Equal("Guest Additions ещё не сообщили адреса", Vbox.ParseGuestProps("  /VirtualBox/GuestAdd/Version = '7.2.22' @ x\n").Note);
    }

    [Theory]
    [InlineData("lan1", true)]
    [InlineData("r1-тест", true)]
    [InlineData("a b", true)]
    [InlineData("-lan", false)]
    [InlineData("a\"b", false)]
    [InlineData("a\nb", false)]
    [InlineData("a\tb", false)]
    [InlineData("  ", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IntnetNames(string? name, bool ok) => Assert.Equal(ok, Vbox.IsIntnetName(name));

    [Fact]
    public void IntnetNameLength()
    {
        Assert.True(Vbox.IsIntnetName(new string('a', 100)));
        Assert.False(Vbox.IsIntnetName(new string('a', 101)));
    }

    // captured from VBoxManage 7.2.22 in the sandbox (QA run 2026-11-30): Cyrillic name, natnetwork, hostonly, bridged, cable off, duplicate MAC
    [Fact]
    public void RealVbox7222OutputDrivesNicsCablesAndDuplicates()
    {
        var a = Vbox.ParseInfo(
            "name=\"QA-A\"\r\nVMState=\"poweroff\"\r\n" +
            "nic1=\"intnet\"\r\nintnet1=\"qa-shared\"\r\nmacaddress1=\"080027277FAA\"\r\ncableconnected1=\"off\"\r\n" +
            "nic2=\"nat\"\r\nmacaddress2=\"080027A1ABFD\"\r\ncableconnected2=\"on\"\r\nnic3=\"none\"\r\n" +
            "nic4=\"bridged\"\r\nbridgeadapter4=\"Intel(R) 82574L Gigabit Network Connection\"\r\nmacaddress4=\"08002787A676\"\r\ncableconnected4=\"on\"\r\n" +
            "nic5=\"none\"\r\nnic6=\"none\"\r\nnic7=\"none\"\r\nnic8=\"none\"\r\n");
        var t = Vbox.ParseInfo(
            "name=\"Тест-ВМ\"\r\nCfgFile=\"C:\\\\Users\\\\Администратор\\\\VirtualBox VMs\\\\Тест-ВМ\\\\Тест-ВМ.vbox\"\r\nVMState=\"saved\"\r\n" +
            "nic1=\"natnetwork\"\r\nnat-network1=\"qa-natnet\"\r\nmacaddress1=\"080027A1ABFD\"\r\ncableconnected1=\"on\"\r\n" +
            "nic2=\"hostonly\"\r\nhostonlyadapter2=\"VirtualBox Host-Only Ethernet Adapter\"\r\nmacaddress2=\"08002714EFF9\"\r\ncableconnected2=\"on\"\r\n");
        var va = new VmNode { Uuid = Guid.NewGuid().ToString(), Name = a["name"], Nics = Vbox.ParseNics(a) };
        var vt = new VmNode { Uuid = Guid.NewGuid().ToString(), Name = t["name"], Nics = Vbox.ParseNics(t) };
        Assert.Equal(new[] { 1, 2, 4 }, va.Nics.Select(n => n.Index));
        Assert.False(va.Nics[0].Connected);
        Assert.Equal(("bridged", "Intel(R) 82574L Gigabit Network Connection"), (va.Nics[2].Type, va.Nics[2].Net));
        Assert.Equal(@"C:\Users\Администратор\VirtualBox VMs\Тест-ВМ\Тест-ВМ.vbox", t["CfgFile"]);
        Assert.Equal(new[] { new Nic(1, "natnetwork", "qa-natnet", "080027A1ABFD"), new Nic(2, "hostonly", "VirtualBox Host-Only Ethernet Adapter", "08002714EFF9") }, vt.Nics);
        Assert.NotNull(Vbox.Blocker(t));
        Assert.Null(Vbox.Blocker(a));

        var dup = Assert.Single(Topology.DuplicateMacs(new[] { va, vt }));
        Assert.Equal("080027A1ABFD", dup.Key);
        Assert.Equal(new[] { (va, 2), (vt, 1) }, dup.Value.Select(x => (x.Vm, x.Nic.Index)));

        // QA-A nic1 is the only qa-shared member here -> auto hub; natnetwork and nat both draw to the cloud; bridged/hostonly draw nothing
        var edges = Topology.Infer(new() { va, vt }, new(), new Dictionary<string, string> { ["qa-shared"] = "qa-shared" });
        Assert.Equal(2, edges.Count(e => e.Kind == EdgeKind.Nat));
        Assert.Single(edges, e => e.Kind == EdgeKind.Hub);
    }

    [Fact]
    public void BlockerOnSavedState()
    {
        Assert.NotNull(Vbox.Blocker(new() { ["VMState"] = "saved" }));
        Assert.NotNull(Vbox.Blocker(new() { ["VMState"] = "aborted-saved" }));
        Assert.Null(Vbox.Blocker(new() { ["VMState"] = "poweroff" }));
    }
}

public class PlatformModelTests
{
    [Fact]
    public void KvNicsMacAndCable()
    {
        var f = new KvFile(
            "ethernet0.present = \"TRUE\"\nethernet0.addressType = \"static\"\nethernet0.address = \"00:50:56:00:00:01\"\nethernet0.generatedAddress = \"00:0c:29:00:00:09\"\n" +
            "ethernet1.present = \"TRUE\"\nethernet1.generatedAddress = \"00:0c:29:aa:bb:cc\"\nethernet1.startConnected = \"false\"\n" +
            "ethernet2.present = \"TRUE\"\nethernet2.addressType = \"generated\"\n");
        Assert.Equal(new[]
        {
            new Nic(0, "bridged", null, "00:50:56:00:00:01", true), new Nic(1, "bridged", null, "00:0c:29:aa:bb:cc", false), new Nic(2, "bridged", null, null, true),
        }, f.Nics());
    }

    static VmNode Vm(string name, params Nic[] nics) => new() { Uuid = Guid.NewGuid().ToString(), Name = name, X = 100, Y = 100, Nics = nics.ToList() };

    [Fact]
    public void InferWithIntnetKeys()
    {
        var segs = new Dictionary<string, string> { ["lab"] = "lab" };
        var direct = Assert.Single(Topology.Infer(new() { Vm("a", new Nic(1, "pvn", "lab")), Vm("b", new Nic(3, "pvn", "lab")) }, new(), segs));
        Assert.Equal((EdgeKind.Direct, "lab"), (direct.Kind, direct.PvnId));
        var hubs = new List<HubNode>();
        Topology.Infer(new() { Vm("a", new Nic(1, "pvn", "lab")), Vm("b", new Nic(1, "pvn", "lab")), Vm("c", new Nic(2, "pvn", "lab")) }, hubs, segs);
        Assert.Equal(("lab", "lab"), (Assert.Single(hubs).Name, hubs[0].PvnId));
        var vm = Vm("n", new Nic(1, "natnetwork", "NatNetwork"), new Nic(2, "pvn", null));
        var nat = Assert.Single(Topology.Infer(new() { vm }, new(), segs));
        Assert.Equal(EdgeKind.Nat, nat.Kind);
        Assert.Equal((vm, 1), Assert.Single(nat.Ends));
    }

    [Fact]
    public void MacHelpers()
    {
        Assert.Equal("0050560000AB", Topology.NormMac("00:50:56:00:00:ab"));
        Assert.Equal("0050560000AB", Topology.NormMac("00-50-56-00-00-AB"));
        Assert.Null(Topology.NormMac("00:50:56"));
        Assert.Null(Topology.NormMac("zz5056000000"));
        Assert.Null(Topology.NormMac(null));
        Assert.Equal("08:00:27:49:9E:82", Topology.FormatMac("080027499e82"));
    }

    [Fact]
    public void DuplicateMacsAcrossAndWithinVms()
    {
        var a = Vm("a", new Nic(0, "nat", null, "00:0c:29:aa:bb:cc"), new Nic(1, "pvn", "x", null), new Nic(2, "pvn", "y", "000C29112233"));
        var b = Vm("b", new Nic(1, "nat", null, "000C29AABBCC"), new Nic(2, "nat", null, null));
        var c = Vm("c", new Nic(1, "nat", null, "00-0C-29-11-22-33"), new Nic(2, "nat", null, "00:0C:29:11:22:33"));
        var d = Topology.DuplicateMacs(new[] { a, b, c });
        Assert.Equal(new[] { "000C29112233", "000C29AABBCC" }, d.Keys.Order());
        Assert.Equal(new[] { a, b }, d["000C29AABBCC"].Select(x => x.Vm));
        Assert.Equal(3, d["000C29112233"].Count);
        Assert.Empty(Topology.DuplicateMacs(new[] { b }));
    }

    static string Temp() => Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".vvm");

    [Fact]
    public void OldSchemeIsVmwareAndVmwareWritesNoUuid()
    {
        var path = Temp();
        try
        {
            File.WriteAllText(path, "{\"vms\":[{\"uuid\":\"1599ef0f-9c74-4611-9ec3-7da485cbbc04\",\"vmx\":\"C:\\\\a\\\\a.vmx\"}]}");
            var s = Scheme.Load(path);
            Assert.Equal(Platform.Vmware, s.Platform);
            Assert.Null(Assert.Single(s.Vms).Uuid);
            Assert.Equal(@"C:\a\a.vmx", s.Vms[0].Id);
            s.Save(path);
            var json = File.ReadAllText(path);
            Assert.Contains("\"platform\": \"Vmware\"", json);
            Assert.DoesNotContain("uuid", json);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void VboxSchemeRoundTrip()
    {
        var s = new Scheme { Platform = Platform.VirtualBox };
        s.Vms.Add(new VmNode { Uuid = "1599ef0f-9c74-4611-9ec3-7da485cbbc04", Vmx = @"C:\Users\Администратор\VirtualBox VMs\probe1\probe1.vbox", Purpose = Purpose.Server });
        s.Hubs.Add(new HubNode { Name = "lan1", PvnId = "lan1" });
        var path = Temp();
        try
        {
            s.Save(path);
            var json = File.ReadAllText(path);
            Assert.Contains("\"platform\": \"VirtualBox\"", json);
            Assert.Contains("\"uuid\": \"1599ef0f-9c74-4611-9ec3-7da485cbbc04\"", json);
            var l = Scheme.Load(path);
            Assert.Equal(Platform.VirtualBox, l.Platform);
            var v = Assert.Single(l.Vms);
            Assert.Equal(("1599ef0f-9c74-4611-9ec3-7da485cbbc04", s.Vms[0].Vmx, Purpose.Server), (v.Id, v.Vmx, v.Purpose));
            Assert.Equal("lan1", Assert.Single(l.Hubs).PvnId);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void VboxSchemeLoadValidates()
    {
        var path = Temp();
        try
        {
            File.WriteAllText(path, """
                {"platform":"VirtualBox",
                 "vms":[null,{"vmx":"C:\\a\\a.vbox"},{"uuid":"nope"},{"uuid":"--delete"},
                        {"uuid":"{1599EF0F-9C74-4611-9EC3-7DA485CBBC04}","vmx":"\\\\srv\\a.vbox"},
                        {"uuid":"aaaaaaaa-0000-0000-0000-00000000000b","vmx":"C:\\a\\a.vbox"},
                        {"uuid":"bbbbbbbb-0000-0000-0000-00000000000b","vmx":"C:\\a\\a.vmx"}],
                 "hubs":[{"name":"ok","pvnId":"lab 1"},{"name":"x","pvnId":"-evil"},{"name":"x","pvnId":"a\"b"},{"name":"x","pvnId":"a\nb"},
                         {"name":"x","pvnId":""},{"name":"x","pvnId":"52 ab 01 02 03 04 05 06-07 08 09 0a 0b 0c 0d 0e"}]}
                """);
            var s = Scheme.Load(path);
            Assert.Equal(new[] { ("1599ef0f-9c74-4611-9ec3-7da485cbbc04", ""), ("aaaaaaaa-0000-0000-0000-00000000000b", @"C:\a\a.vbox"), ("bbbbbbbb-0000-0000-0000-00000000000b", "") },
                s.Vms.Select(v => (v.Uuid!, v.Vmx)));
            Assert.Equal(new[] { "lab 1", "52 ab 01 02 03 04 05 06-07 08 09 0a 0b 0c 0d 0e" }, s.Hubs.Select(h => h.PvnId));

            File.WriteAllText(path, "{\"platform\":\"HyperV\"}");
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => Scheme.Load(path));
            File.WriteAllText(path, "{\"platform\":7}");
            Assert.ThrowsAny<System.Text.Json.JsonException>(() => Scheme.Load(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SchemeLoadDropsDuplicateVmsAndKeepsAutoFlag()
    {
        var path = Temp();
        try
        {
            File.WriteAllText(path, """
                {"vms":[{"vmx":"C:\\a\\a.vmx","x":1},{"vmx":"c:\\A\\.\\A.VMX","x":2},{"vmx":"C:\\b\\b.vmx"}],
                 "hubs":[{"name":"h","pvnId":"52 ab 01 02 03 04 05 06-07 08 09 0a 0b 0c 0d 0e","auto":true}]}
                """);
            var s = Scheme.Load(path);
            Assert.Equal(new[] { 1d, 0d }, s.Vms.Select(v => v.X)); // first entry wins
            Assert.True(Assert.Single(s.Hubs).Auto);
            s.Hubs.Add(new HubNode { Name = "u", PvnId = "52 ab 01 02 03 04 05 06-07 08 09 0a 0b 0c 0d 0f" });
            s.Save(path);
            Assert.Single(Regex.Matches(File.ReadAllText(path), "\"auto\": true"));
            Assert.DoesNotContain("\"auto\": false", File.ReadAllText(path));

            File.WriteAllText(path, """
                {"platform":"VirtualBox","vms":[{"uuid":"1599ef0f-9c74-4611-9ec3-7da485cbbc04"},{"uuid":"{1599EF0F-9C74-4611-9EC3-7DA485CBBC04}"}]}
                """);
            Assert.Single(Scheme.Load(path).Vms);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AppSettingsDefaultsAndRoundTrip()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "settings.json");
        try
        {
            Assert.False(AppSettings.Load(path).AdapterLabels); // missing
            new AppSettings(true).Save(path);
            Assert.Contains("\"adapterLabels\": true", File.ReadAllText(path));
            Assert.True(AppSettings.Load(path).AdapterLabels);
            File.WriteAllText(path, "{ broken");
            Assert.False(AppSettings.Load(path).AdapterLabels);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }
}
