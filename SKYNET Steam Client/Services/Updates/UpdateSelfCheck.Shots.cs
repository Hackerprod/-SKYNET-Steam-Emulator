using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SKYNET.Client.Models;
using SKYNET.Client.Views;

namespace SKYNET.Client.Services.Updates;

/// <summary>`--verify-launcher-updates --shots &lt;folder&gt;`: renders the game settings window in each update state to PNG files for a visual pass (no game, no server).</summary>
internal static class UpdateSelfCheckShots
{
    public static void Render(string dir)
    {
        Directory.CreateDirectory(dir);
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var cases = new (string Name, UpdateStatus? Status, bool Running)[]
        {
            ("initial", null, false),
            ("uptodate", new UpdateStatus { State = UpdateState.UpToDate, LocalVersion = 7007, ServerVersion = 7007 }, false),
            ("available", new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7007, ServerVersion = 7010, ChangedFiles = 123, MissingFiles = 4, DownloadBytes = 1_288_490_188L }, false),
            ("managed", new UpdateStatus { State = UpdateState.UpdateAvailable, ManagedBySteam = true, Verified = true, LocalVersion = 7007, ServerVersion = 7010, ChangedFiles = 1, DownloadBytes = 3 * 1024 * 1024 }, false),
            ("updating", new UpdateStatus { State = UpdateState.ServerUpdating }, false),
            ("nonetwork", new UpdateStatus { State = UpdateState.NoNetwork }, false),
            ("unsupported", new UpdateStatus { State = UpdateState.Unsupported, Detail = "Only a Dota 2 install (a folder with game\\dota\\steam.inf above the exe) can be checked." }, false),
            ("running", null, true),
            ("update-available", new UpdateStatus { State = UpdateState.UpdateAvailable, LocalVersion = 7004, ServerVersion = 7007, ChangedFiles = 123, MissingFiles = 4, DownloadBytes = 1_288_490_188L }, false),
            ("update-running", null, false),
            ("update-cancelling", null, false),
            ("update-diskfull", null, false),
            ("update-nospace", null, false),
            ("update-newer", null, false),
            ("update-done", null, false),
            ("unfinished", new UpdateStatus { State = UpdateState.UpToDate, Unfinished = true, LocalVersion = 7007, ServerVersion = 7007 }, false),
        };
        foreach (var scale in new[] { 1.0, 1.5 })
        {
            foreach (var c in cases)
            {
                var game = new GameEntry { Name = "Dota 2", AppId = 570, ExecutablePath = @"D:\Games\Dota 2 beta\game\bin\win64\dota2.exe" };
                var win = new GameSettingsWindow(game) { WindowStartupLocation = WindowStartupLocation.Manual, Left = 40, Top = 40 };
                win.Show();
                var status = (TextBlock)win.FindName("TUpdateStatus");
                var bar = (ProgressBar)win.FindName("PUpdate");
                if (c.Status != null) status.Text = c.Status.Headline;
                if (c.Running)
                {
                    status.Text = "Reading files...";
                    bar.Value = 0.42;
                    bar.Visibility = Visibility.Visible;
                    ((Button)win.FindName("BCheck")).IsEnabled = false;
                    ((Button)win.FindName("BCheckFull")).IsEnabled = false;
                    ((Button)win.FindName("BCheckCancel")).Visibility = Visibility.Visible;
                }
                var update = (Button)win.FindName("BUpdate");
                var updateCancel = (Button)win.FindName("BUpdateCancel");
                var detail = (TextBlock)win.FindName("TUpdateDetail");
                switch (c.Name)
                {
                    case "update-available":
                    case "unfinished":
                        update.IsEnabled = true;
                        break;
                    case "update-running":
                    case "update-cancelling":
                        status.Text = c.Name == "update-running" ? "Updating: file 3 of 12." : "Stopping...";
                        bar.Value = 0.42;
                        bar.Visibility = Visibility.Visible;
                        detail.Text = "540 MB of 1.2 GB  -  18.4 MB/s" + Environment.NewLine + "game/dota/maps/dota_with_a_rather_long_name/very_long_folder_name/pak01_dir.vpk";
                        detail.Visibility = Visibility.Visible;
                        updateCancel.Visibility = Visibility.Visible;
                        updateCancel.IsEnabled = c.Name == "update-running";
                        ((Button)win.FindName("BCheck")).IsEnabled = false;
                        ((Button)win.FindName("BCheckFull")).IsEnabled = false;
                        break;
                    case "update-diskfull":
                        status.Text = "The disk is full while writing game/dota/pak01_dir.vpk. Free some space on D:\\ and press UPDATE to continue.";
                        update.IsEnabled = true;
                        break;
                    case "update-nospace":
                        status.Text = "The update needs 1.4 GB free on D:\\ and there is 0.9 GB. Free some space and try again.";
                        update.IsEnabled = true;
                        break;
                    case "update-newer":
                        status.Text = "Your install (7010) is newer than the server's (7007). SKYNET does not install older versions.";
                        break;
                    case "update-done":
                        status.Text = "Updated to version 7007: 12 files changed, 1.2 GB downloaded.";
                        break;
                }
                // scroll the body to the end so the updates section is in view
                var scroll = FindScroll(win);
                scroll?.ScrollToEnd();
                win.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
                var w = (int)Math.Ceiling(win.ActualWidth * scale);
                var h = (int)Math.Ceiling(win.ActualHeight * scale);
                var bmp = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                bmp.Render(win);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var fs = File.Create(Path.Combine(dir, c.Name + "-" + (int)(scale * 100) + ".png"))) enc.Save(fs);
                win.Close();
            }

            // the confirmation the Play button shows for an unfinished update
            var dlg = Dialog.ForPicture("Unfinished update", InstallRecord.UnfinishedMessage(UnfinishedExe) ?? "", "LAUNCH ANYWAY");
            dlg.WindowStartupLocation = WindowStartupLocation.Manual; dlg.Left = 40; dlg.Top = 40;
            dlg.Show();
            dlg.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
            var dw = (int)Math.Ceiling(dlg.ActualWidth * scale); var dh = (int)Math.Ceiling(dlg.ActualHeight * scale);
            var dbmp = new RenderTargetBitmap(dw, dh, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            dbmp.Render(dlg);
            var denc = new PngBitmapEncoder();
            denc.Frames.Add(BitmapFrame.Create(dbmp));
            using (var dfs = File.Create(Path.Combine(dir, "launch-anyway-" + (int)(scale * 100) + ".png"))) denc.Save(dfs);
            dlg.Close();
            try { Directory.Delete(Path.Combine(Path.GetTempPath(), "skynet-shot-" + System.Diagnostics.Process.GetCurrentProcess().Id), true); } catch (Exception) { }
        }
    }

    // a throw-away install whose record says the update was not finished, so the dialog shows the real text
    private static string UnfinishedExe
    {
        get
        {
            var root = Path.Combine(Path.GetTempPath(), "skynet-shot-" + System.Diagnostics.Process.GetCurrentProcess().Id);
            Directory.CreateDirectory(Path.Combine(root, "game", "dota"));
            File.WriteAllText(Path.Combine(root, "game", "dota", "steam.inf"), "ClientVersion=7007");
            InstallRecord.WriteHeader(root, 570, new InstallHeader { State = "updating" });
            return Path.Combine(root, "game", "bin", "win64", "dota2.exe");
        }
    }

    private static ScrollViewer? FindScroll(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            var found = FindScroll(child);
            if (found != null) return found;
        }
        return null;
    }
}
