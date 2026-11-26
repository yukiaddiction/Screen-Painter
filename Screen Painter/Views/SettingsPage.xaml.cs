using System;
using Microsoft.Maui.Controls;
using Screen_Painter.Models;
using Screen_Painter.ViewModels;

namespace Screen_Painter.Views;

public partial class SettingsPage : ContentPage
{
    private readonly SettingsViewModel _viewModel;

    public SettingsPage(SettingsViewModel viewModel)
    {
        InitializeComponent();
        BindingContext = _viewModel = viewModel;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        try
        {
            await _viewModel.CheckBatteryStatusAsync();
            await _viewModel.LoadAccountsAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsPage OnAppearing Error]: {ex}");
        }
    }

    /// <summary>
    /// Deleting an account also orphans every collection that resolved its folders through it, so
    /// the tap is confirmed here before the command runs.
    /// </summary>
    private async void OnDeleteAccountClicked(object sender, EventArgs e)
    {
        try
        {
            if (sender is not Button button || button.CommandParameter is not CloudAccount account)
                return;

            bool confirmed = await ShellHelper.DisplayAlert(
                "Delete Account",
                $"Delete '{account.Name}'? Collections that use it will stop resolving their cloud folder.",
                "Delete",
                "Cancel");

            if (confirmed && _viewModel.DeleteAccountCommand.CanExecute(account))
            {
                _viewModel.DeleteAccountCommand.Execute(account);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsPage Delete Account Error]: {ex}");
        }
    }
}
