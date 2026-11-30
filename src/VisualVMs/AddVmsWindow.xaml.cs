using System.Windows;

namespace VisualVMs;

public partial class AddVmsWindow : Window
{
    public class Row
    {
        public bool Selected { get; set; }
        public string Name { get; set; } = "";
        /// <summary>VMware: vmx path. VirtualBox: UUID.</summary>
        public string Id { get; set; } = "";
        public int PurposeIndex { get; set; } = (int)Purpose.Client;
    }

    readonly List<Row> rows;

    public List<(string Id, Purpose Purpose)> Result { get; } = new();

    public AddVmsWindow(List<(string Name, string Id)> vms)
    {
        InitializeComponent();
        rows = vms.Select(v => new Row { Name = v.Name, Id = v.Id }).ToList();
        VmGrid.ItemsSource = rows;
    }

    void Add_Click(object sender, RoutedEventArgs e)
    {
        Result.AddRange(rows.Where(r => r.Selected).Select(r => (r.Id, (Purpose)r.PurposeIndex)));
        if (Result.Count == 0) { MessageBox.Show(this, "Отметьте хотя бы одну ВМ", Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        DialogResult = true;
    }
}
