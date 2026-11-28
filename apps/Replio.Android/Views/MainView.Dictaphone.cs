using Android.Content;
using Replio.Android.Platform.Calls;

namespace Replio.Android.Views;

/// <summary>
/// Settings → Встречи → «Диктофон»: puts the quick settings tile and the home screen widget in place (Android asks
/// itself), and lets Replio run in the background so a long recording with the screen off is not cut.
/// </summary>
public partial class MainView
{
    private void UpdateDictaphoneCard()
    {
        Context context = global::Android.App.Application.Context;
        DictaphoneTitle.Text = CallText.Get("DictaphoneTitle");
        DictaphoneHint.Text = CallText.Get("DictaphoneHint");
        DictaphoneTileButton.Content = CallText.Get("DictaphoneAddTile");
        DictaphoneTileButton.IsVisible = Dictaphone.CanAskForTile;
        DictaphoneWidgetButton.Content = CallText.Get("DictaphoneAddWidget");
        DictaphoneWidgetButton.IsVisible = Dictaphone.CanAskForWidget(context);
        DictaphoneTileManual.Text = CallText.Get("DictaphoneTileManual");
        DictaphoneTileManual.IsVisible = !Dictaphone.CanAskForTile;
        DictaphoneBatteryHint.Text = CallText.Get("DictaphoneBatteryHint");
        DictaphoneBatteryButton.Content = CallText.Get("DictaphoneBattery");
        DictaphoneBatteryPanel.IsVisible = !IsIgnoringBatteryOptimizations(context);
    }

    private void DictaphoneTile_OnClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        Context context = MainActivity.Current ?? global::Android.App.Application.Context;
        Dictaphone.AskForTile(context, added =>
        {
            if (added)
            {
                CallAssistant.Toast(CallText.Get("DictaphoneTileAdded"));
            }
        });
    }

    private void DictaphoneWidget_OnClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        Context context = MainActivity.Current ?? global::Android.App.Application.Context;
        if (!Dictaphone.AskForWidget(context))
        {
            CallAssistant.Toast(CallText.Get("DictaphoneWidgetFailed"));
        }
    }

    private void DictaphoneBattery_OnClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e) =>
        RequestIgnoreBatteryOptimizations(MainActivity.Current ?? global::Android.App.Application.Context);
}
