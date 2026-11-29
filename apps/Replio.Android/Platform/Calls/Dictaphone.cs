using Android;
using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Runtime;
using Android.Service.QuickSettings;
using Android.Views;
using Android.Widget;

namespace Replio.Android.Platform.Calls;

/// <summary>
/// The phone as a dictaphone: a tile in the quick settings and a widget on the home screen start and stop a
/// recording with one tap, without opening Replio, on the lock screen too. The recording itself runs in the
/// background service (the «microphone» type, the processor kept awake), so it goes on with the screen off; the
/// tile and the widget show it while it lasts.
/// </summary>
public static class Dictaphone
{
    /// <summary>The recording started or stopped (or the process has just started): the tile and the widget show it.</summary>
    public static void Refresh()
    {
        Context context = global::Android.App.Application.Context;
        RecordWidget.UpdateAll(context);
        RecordTileService.RequestUpdate(context);
    }

    /// <summary>Android 13 and later ask «Добавить плитку Replio?» themselves; before, the user adds it in the shade.</summary>
    public static bool CanAskForTile => OperatingSystem.IsAndroidVersionAtLeast(33);

    public static bool CanAskForWidget(Context context)
    {
        try
        {
            return AppWidgetManager.GetInstance(context)?.IsRequestPinAppWidgetSupported == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The system card «Добавить плитку?»; <paramref name="done"/> gets true once the tile is in the shade.</summary>
    public static void AskForTile(Context context, Action<bool> done)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            done(false);
            return;
        }

        try
        {
            var manager = context.GetSystemService(Context.StatusBarService) as StatusBarManager;
            if (manager == null)
            {
                done(false);
                return;
            }

            manager.RequestAddTileService(
                RecordTileService.Component(context),
                CallText.Get("TileLabel"),
                Icon.CreateWithResource(context, Resource.Drawable.ic_stat_mic),
                context.MainExecutor!,
                new TileAnswer(result => done(result is (int)TileAddRequestResult.TileAdded or (int)TileAddRequestResult.TileAlreadyAdded)));
        }
        catch (Exception ex)
        {
            PhonePlatform.Log("[dictaphone] Tile request failed: " + ex.Message);
            done(false);
        }
    }

    /// <summary>The launcher's card «Добавить виджет?»; false when the launcher cannot.</summary>
    public static bool AskForWidget(Context context)
    {
        try
        {
            AppWidgetManager? manager = AppWidgetManager.GetInstance(context);
            return manager?.IsRequestPinAppWidgetSupported == true && manager.RequestPinAppWidget(RecordWidget.Component(context), null, null);
        }
        catch (Exception ex)
        {
            PhonePlatform.Log("[dictaphone] Widget request failed: " + ex.Message);
            return false;
        }
    }

    private sealed class TileAnswer(Action<int> done) : Java.Lang.Object, Java.Util.Functions.IConsumer
    {
        public void Accept(Java.Lang.Object? t) => done(t is Java.Lang.Integer value ? value.IntValue() : -1);
    }
}

/// <summary>
/// A tap on the tile or the widget: an invisible screen for a moment, because Android lets an app take the
/// microphone in the background only when it starts from something the user sees. It shows over the lock screen.
/// </summary>
[Activity(
    Theme = "@android:style/Theme.Translucent.NoTitleBar",
    ExcludeFromRecents = true,
    NoHistory = true,
    TaskAffinity = "ru.replio.app.dictaphone",
    LaunchMode = LaunchMode.SingleInstance)]
public class DictaphoneActivity : Activity
{
    /// <summary>Only starts a recording (a meeting reminder): a tap while one is going does not stop it.</summary>
    public const string StartOnlyExtra = "ru.replio.app.START_ONLY";

    public static Intent IntentFor(Context context, bool startOnly = false)
    {
        var intent = new Intent(context, typeof(DictaphoneActivity));
        intent.AddFlags(ActivityFlags.NewTask | ActivityFlags.NoAnimation);
        if (startOnly)
        {
            intent.PutExtra(StartOnlyExtra, true);
        }

        return intent;
    }

    public static PendingIntent PendingFor(Context context, bool startOnly = false) =>
        PendingIntent.GetActivity(context, startOnly ? 4121 : 4120, IntentFor(context, startOnly), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (OperatingSystem.IsAndroidVersionAtLeast(27))
        {
            SetShowWhenLocked(true);
        }

        CallAssistant assistant = CallAssistant.Instance;
        if (assistant.IsRecording && Intent?.GetBooleanExtra(StartOnlyExtra, false) == true)
        {
            // «Записать» on a meeting reminder while a recording already goes on: it goes on.
        }
        else if (!assistant.IsRecording && CheckSelfPermission(Manifest.Permission.RecordAudio) != Permission.Granted)
        {
            // The microphone was never allowed: Replio opens and asks for it.
            CallAssistant.Toast(CallText.Get("DictaphoneNeedsMic"));
            try
            {
                var open = new Intent(this, typeof(MainActivity));
                open.AddFlags(ActivityFlags.NewTask);
                StartActivity(open);
            }
            catch (Exception ex)
            {
                PhonePlatform.Log("[dictaphone] Replio could not be opened: " + ex.Message);
            }
        }
        else
        {
            PhonePlatform.Log(assistant.IsRecording ? "[dictaphone] Stop from the tile or the widget." : "[dictaphone] Recording from the tile or the widget.");
            assistant.ToggleRecording();
        }

        Finish();
        OverridePendingTransition(0, 0);
    }
}

/// <summary>«Replio: запись» in the quick settings: on while recording, a tap starts or stops.</summary>
[Service(
    Name = "ru.replio.app.RecordTileService",
    Label = "@string/tile_label",
    Icon = "@drawable/ic_stat_mic",
    Permission = "android.permission.BIND_QUICK_SETTINGS_TILE",
    Exported = true)]
[IntentFilter(new[] { "android.service.quicksettings.action.QS_TILE" })]
[MetaData("android.service.quicksettings.TOGGLEABLE_TILE", Value = "true")]
public class RecordTileService : TileService
{
    private static RecordTileService? _listening;

    public static ComponentName Component(Context context) =>
        new(context, Java.Lang.Class.FromType(typeof(RecordTileService)));

    public static void RequestUpdate(Context context)
    {
        if (_listening is { } shown)
        {
            shown.Show();
            return;
        }

        try
        {
            RequestListeningState(context, Component(context));
        }
        catch (Exception ex)
        {
            // The tile is not in the shade.
            PhonePlatform.Log("[dictaphone] Tile not refreshed: " + ex.Message);
        }
    }

    public override void OnStartListening()
    {
        base.OnStartListening();
        _listening = this;
        Show();
    }

    public override void OnStopListening()
    {
        if (ReferenceEquals(_listening, this))
        {
            _listening = null;
        }

        base.OnStopListening();
    }

    public override void OnClick()
    {
        base.OnClick();
        CallAssistant assistant = CallAssistant.Instance;
        if (IsLocked && IsSecure && !assistant.IsRecording && !assistant.IsReady)
        {
            // Replio itself is not running yet (after a reboot): its screen cannot start over the lock screen.
            UnlockAndRun(new Java.Lang.Runnable(Open));
            return;
        }

        Open();
    }

    private void Open()
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
            {
                StartActivityAndCollapse(DictaphoneActivity.PendingFor(this));
            }
            else
            {
#pragma warning disable CA1422 // The PendingIntent overload exists only since Android 14.
                StartActivityAndCollapse(DictaphoneActivity.IntentFor(this));
#pragma warning restore CA1422
            }
        }
        catch (Exception ex)
        {
            PhonePlatform.Log("[dictaphone] Tile tap failed: " + ex.Message);
            CallAssistant.Toast(CallText.Get("NotReady"));
        }
    }

    private void Show()
    {
        Tile? tile = QsTile;
        if (tile == null)
        {
            return;
        }

        bool recording = CallAssistant.Instance.IsRecording;
        tile.State = recording ? TileState.Active : TileState.Inactive;
        tile.Label = CallText.Get("TileLabel");
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            tile.Subtitle = CallText.Get(recording ? "DictaphoneRecording" : "DictaphoneRecord");
        }

        tile.Icon = Icon.CreateWithResource(this, recording ? Resource.Drawable.ic_rp_stop : Resource.Drawable.ic_stat_mic);
        tile.UpdateTile();
    }
}

/// <summary>The home screen widget: a round button and «Записать»; while recording a red stop button and the time.</summary>
[BroadcastReceiver(Name = "ru.replio.app.RecordWidget", Label = "@string/widget_label", Exported = true)]
[IntentFilter(new[] { AppWidgetManager.ActionAppwidgetUpdate })]
[MetaData(AppWidgetManager.MetaDataAppwidgetProvider, Resource = "@xml/replio_widget")]
public class RecordWidget : AppWidgetProvider
{
    public static ComponentName Component(Context context) =>
        new(context, Java.Lang.Class.FromType(typeof(RecordWidget)));

    public static void UpdateAll(Context context)
    {
        try
        {
            AppWidgetManager? manager = AppWidgetManager.GetInstance(context);
            int[]? ids = manager?.GetAppWidgetIds(Component(context));
            if (manager != null && ids is { Length: > 0 })
            {
                manager.UpdateAppWidget(ids, Build(context));
            }
        }
        catch (Exception ex)
        {
            PhonePlatform.Log("[dictaphone] Widget not refreshed: " + ex.Message);
        }
    }

    public override void OnUpdate(Context? context, AppWidgetManager? appWidgetManager, int[]? appWidgetIds)
    {
        if (context != null && appWidgetManager != null && appWidgetIds is { Length: > 0 })
        {
            appWidgetManager.UpdateAppWidget(appWidgetIds, Build(context));
        }
    }

    private static RemoteViews Build(Context context)
    {
        CallAssistant assistant = CallAssistant.Instance;
        bool recording = assistant.IsRecording;
        var views = new RemoteViews(context.PackageName, Resource.Layout.replio_widget);
        views.SetOnClickPendingIntent(Resource.Id.widget_root, DictaphoneActivity.PendingFor(context));
        views.SetInt(Resource.Id.widget_button, "setBackgroundResource", recording ? Resource.Drawable.widget_button_recording : Resource.Drawable.widget_button);
        views.SetViewVisibility(Resource.Id.widget_icon_mic, recording ? ViewStates.Gone : ViewStates.Visible);
        views.SetViewVisibility(Resource.Id.widget_icon_stop, recording ? ViewStates.Visible : ViewStates.Gone);
        views.SetTextViewText(Resource.Id.widget_title, CallText.Get(recording ? "DictaphoneRecording" : "DictaphoneRecord"));
        views.SetTextViewText(Resource.Id.widget_subtitle, CallText.Get("DictaphoneSubtitle"));
        views.SetViewVisibility(Resource.Id.widget_subtitle, recording ? ViewStates.Gone : ViewStates.Visible);
        views.SetViewVisibility(Resource.Id.widget_timer, recording ? ViewStates.Visible : ViewStates.Gone);
        // The chronometer counts by itself from when the recording started (time since boot, as Android wants it).
        long since = recording ? (long)Math.Max(0, (DateTime.Now - assistant.RecordingStarted).TotalMilliseconds) : 0;
        views.SetChronometer(Resource.Id.widget_timer, SystemClock.ElapsedRealtime() - since, null, recording);
        return views;
    }
}
