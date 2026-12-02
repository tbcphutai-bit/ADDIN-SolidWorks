using System.Windows.Forms;
using ADDIN.UI;

namespace ADDIN
{
    public partial class BomTaskPaneControl
    {
        private AddinSettingsControl addinSettings;

        private void EnsureSettingsTab()
        {
            if (tabBom.TabPages.ContainsKey("tabSettings")) return;
            var settings = addinSettings = new AddinSettingsControl
            {
                RunCommand = action => RunAddinCommand("Settings", action)
            };
            settings.SetSldWorks(swApp);
            var page = new TabPage("Settings") { Name = "tabSettings",
                BackColor = TaiTheme.Page, UseVisualStyleBackColor = false, Padding = Padding.Empty };
            page.Controls.Add(settings);
            tabBom.TabPages.Add(page);
            tabBom.SelectedIndexChanged += (sender, e) =>
            {
                if (tabBom.SelectedTab == page) settings.ReloadIfUnchanged();
            };
        }
    }
}
