using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace ADDIN.UI
{
    public partial class RepairHoleTaskPaneView : UserControl
    {
        internal event Action<RepairHoleRowViewModel> RowActivated;
        private bool nativeCommand;

        public RepairHoleTaskPaneView()
        {
            InitializeComponent();
            RepairGrid.PreviewMouseLeftButtonDown += OnRowMouseDown;
            RepairGrid.SelectionChanged += (s, e) => ActivateRow(RepairGrid.SelectedItem as RepairHoleRowViewModel);
        }

        internal void ConfigureForNativeCommand()
        {
            nativeCommand = true;
            RepairGrid.SelectionUnit = DataGridSelectionUnit.FullRow;
            RepairGrid.IsReadOnly = true;
            // The native PMP owns the editor. The embedded table only displays
            // values, so no WPF textbox can capture focus inside its HWND host.
            int repairIndex = RepairGrid.Columns.Count - 1;
            RepairGrid.Columns[repairIndex] = new DataGridTextColumn {
                Header = "Repair", Binding = new Binding(nameof(RepairHoleRowViewModel.RepairInput)),
                IsReadOnly = true, Width = new DataGridLength(1, DataGridLengthUnitType.Star),
                MinWidth = 58, ElementStyle = (Style)FindResource("CenterNumberStyle")
            };
            Background = Brushes.White;
            ScanPrompt.Visibility = Visibility.Collapsed;
            ScanAction.Visibility = Visibility.Collapsed;
            RepairActions.Visibility = Visibility.Collapsed;
            NativeDiagram.Visibility = Visibility.Visible;
            GuideNote.Text = "Bấm dòng để làm sáng các lỗ trên 3D.\nNhập ô Repair (mm) bên dưới bảng.\n4.2 (tròn), 5x25 (slot); trống = bỏ qua.\nRCM là gợi ý · ✓ Repair · ✕ Hủy.";
        }

        internal void SelectRepairRow(RepairHoleRowViewModel row)
        {
            if (!nativeCommand || row == null || !RepairGrid.Items.Contains(row)) return;
            RepairGrid.SelectedItem = row;
            RepairGrid.ScrollIntoView(row);
        }

        private void OnRowMouseDown(object sender, MouseButtonEventArgs args)
        {
            if (!nativeCommand) return;
            var row = FindParent<DataGridRow>(args.OriginalSource as DependencyObject);
            var value = row == null ? null : row.Item as RepairHoleRowViewModel;
            if (value == null) return;
            bool alreadySelected = ReferenceEquals(RepairGrid.SelectedItem, value);
            SelectRepairRow(value);
            if (alreadySelected) ActivateRow(value);
            // Native focus is assigned after this event returns. Prevent the
            // grid's default mouse handler from taking it back into WPF.
            args.Handled = true;
        }

        private void ActivateRow(RepairHoleRowViewModel row)
        { if (nativeCommand) RowActivated?.Invoke(row); }

        private static T FindParent<T>(DependencyObject value) where T : DependencyObject
        {
            while (value != null)
            {
                if (value is T match) return match;
                value = value is Visual || value is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(value) : LogicalTreeHelper.GetParent(value);
            }
            return null;
        }
    }
}