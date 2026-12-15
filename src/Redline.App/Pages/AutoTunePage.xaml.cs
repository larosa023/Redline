using Microsoft.UI.Xaml.Controls;
using Redline.App.ViewModels;
using Redline.Core.AutoTune;

namespace Redline.App.Pages;

public sealed partial class AutoTunePage : UserControl
{
    public ShellViewModel Vm { get; }

    public AutoTunePage(ShellViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        ModePicker.SelectedIndex = 0;
        CheckProfile.ItemsSource = vm.AutoTune.CheckProfiles;
        vm.AutoTune.CheckProfiles.CollectionChanged += (_, _) => SyncCheckProfile();
        vm.AutoTune.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AutoTuneViewModel.CheckProfileId)) SyncCheckProfile(); };
        foreach (var m in vm.AutoTune.CheckLengths) CheckLength.Items.Add(new ComboBoxItem { Content = $"{m} minutes", Tag = m });
        CheckLength.SelectedItem = CheckLength.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == vm.AutoTune.CheckMinutes);
        SyncCheckProfile();
    }

    bool _syncing;

    void SyncCheckProfile()
    {
        _syncing = true;
        CheckProfile.SelectedItem = Vm.AutoTune.CheckProfiles.FirstOrDefault(p => p.Id == Vm.AutoTune.CheckProfileId);
        _syncing = false;
    }

    void OnCheckProfile(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncing && CheckProfile.SelectedItem is ProfileChoice p) Vm.AutoTune.CheckProfileId = p.Id;
    }

    void OnCheckLength(object sender, SelectionChangedEventArgs e)
    {
        if (CheckLength.SelectedItem is ComboBoxItem { Tag: int m }) Vm.AutoTune.CheckMinutes = m;
    }

    void OnModeChanged(object sender, SelectionChangedEventArgs e)
    {
        Vm.AutoTune.Mode = ModePicker.SelectedIndex == 1 ? AutoTuneMode.Efficiency : AutoTuneMode.Performance;
        if (ModePicker.SelectedIndex == 1) Vm.AutoTune.MemoryOnly = false;   // memory-only is a Performance run
    }
}
