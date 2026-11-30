using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace VisualVMs;

public partial class CreateVmWindow : Window
{
    const string Win11 = "Windows 11";

    static readonly (string Label, string Vmware, string Vbox, int Ram, int Cpu, int Disk)[] Oses =
    {
        ("Debian", "debian13-64", "Debian_64", 2048, 2, 20),
        ("Ubuntu", "ubuntu-64", "Ubuntu_64", 2048, 2, 20),
        ("Другой Linux 64-бит", "other6xlinux-64", "Linux_64", 2048, 2, 20),
        ("Windows 10", "windows9-64", "Windows10_64", 4096, 2, 60),
        (Win11, "windows11-64", "Windows11_64", 4096, 2, 64),
        ("Windows Server", "windows2019srv-64", "Windows2019_64", 4096, 2, 60),
        ("Другая", "other-64", "Other_64", 1024, 1, 16),
    };

    readonly Platform platform;
    readonly string root;

    public CreateVmRequest? Request { get; private set; }

    /// <param name="root">The platform's folder for new VMs (checked for a clashing VM folder).</param>
    public CreateVmWindow(Platform platform, string root)
    {
        (this.platform, this.root) = (platform, root);
        InitializeComponent();
        if (platform == Platform.VirtualBox)
            Win11Hint.Text = "ВМ создаётся с EFI и TPM 2.0. Если установщик всё равно пишет, что ПК не соответствует требованиям, нажмите Shift+F10 и выполните:\n"
                             + @"reg add HKLM\SYSTEM\Setup\LabConfig /v BypassTPMCheck /t REG_DWORD /d 1 /f" + "\nТо же для BypassSecureBootCheck и BypassRAMCheck.";
        OsBox.ItemsSource = Oses.Select(o => o.Label);
        OsBox.SelectedIndex = 0;
        Loaded += (_, _) => NameBox.Focus();
    }

    void OsBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var o = Oses[OsBox.SelectedIndex];
        (RamBox.Text, CpuBox.Text, DiskBox.Text) = (o.Ram.ToString(), o.Cpu.ToString(), o.Disk.ToString());
        Win11Hint.Visibility = o.Label == Win11 ? Visibility.Visible : Visibility.Collapsed;
    }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Образ диска (*.iso)|*.iso|Все файлы|*.*" };
        if (d.ShowDialog(this) == true) IsoBox.Text = d.FileName;
    }

    void Create_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(RamBox.Text, out var ram) || !int.TryParse(CpuBox.Text, out var cpu) || !int.TryParse(DiskBox.Text, out var disk))
        {
            MessageBox.Show(this, "ОЗУ, ядра и диск — целые числа", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var o = Oses[OsBox.SelectedIndex];
        var r = new CreateVmRequest(NameBox.Text, platform == Platform.VirtualBox ? o.Vbox : o.Vmware, IsoBox.Text.Trim().Trim('"'), ram, cpu, disk, (Purpose)PurposeBox.SelectedIndex);
        if ((platform == Platform.VirtualBox ? Vbox.Validate(r, root) : Vmware.Validate(r, root)) is { } err)
        {
            MessageBox.Show(this, err, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        Request = r;
        DialogResult = true;
    }
}
