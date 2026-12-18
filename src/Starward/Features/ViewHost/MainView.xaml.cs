using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Starward.Features.Background;
using Starward.Features.DboZero;
using Starward.Features.Passport;
using System;
using System.IO;
using System.Threading.Tasks;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Starward.Features.ViewHost;

/// <summary>
/// 第一階段改造：主畫面改為 DBOZero 更新頁。
/// 米哈遊的遊戲選擇器／抽卡／戰績／截圖／通行證入口與路由已移除，
/// Features 程式碼先保留不刪（第二階段清單見 README-套用說明.md）。
/// 更新邏輯來自 DBOZero-Updater 的 Placeholder 假資料流程（見 Features/DboZero）。
/// </summary>
[INotifyPropertyChanged]
public sealed partial class MainView : UserControl
{

    public static MainView Current { get; private set; }


    private readonly DboPathService _pathService = new();
    private readonly IDboVersionChecker _versionChecker = new PlaceholderVersionChecker();
    private readonly IDboUpdateEngine _updateEngine = new PlaceholderUpdateEngine();

    private string? _gameDir;
    private string? _localVersion;
    private DboVersionInfo? _pendingUpdate;


    public MainView()
    {
        Current = this;
        this.InitializeComponent();
        LoadBackground();
        TryRestoreLastGameDir();
    }



    #region 相容保留（第二階段刪 GameRecord 時一併移除）

    // Features/GameRecord 仍引用這兩個成員；第一階段保留空實作避免編譯牽連，
    // UI 上沒有任何登入入口，永遠回傳 null。
    public PassportUserInfoModel? CurrentPassportUser { get; private set; }

    public Task<PassportUserInfoModel?> HypLoginAsync() => Task.FromResult<PassportUserInfoModel?>(null);

    #endregion



    #region 導航

    private void NavigationView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is NavigationViewItem item)
        {
            bool about = item.Tag as string == "DboAbout";
            UpdatePanel.Visibility = about ? Visibility.Collapsed : Visibility.Visible;
            AboutPanel.Visibility = about ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    #endregion



    #region 背景（自訂圖片 + Starward 主題色擷取）

    private void LoadBackground()
    {
        try
        {
            string? bgPath = _pathService.GetBackgroundPath();
            if (string.IsNullOrEmpty(bgPath) || !File.Exists(bgPath))
            {
                BackgroundImage.Source = null;
                BackgroundImage.Opacity = 0;
                return;
            }
            BackgroundImage.Source = new BitmapImage(new Uri(bgPath));
            BackgroundImage.Opacity = 1;
            _ = ExtractAccentColorAsync(bgPath);
        }
        catch
        {
            BackgroundImage.Source = null;
            BackgroundImage.Opacity = 0;
        }
    }


    private async Task ExtractAccentColorAsync(string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(fs.AsRandomAccessStream());
            var pixelData = await decoder.GetPixelDataAsync(
                Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                new Windows.Graphics.Imaging.BitmapTransform(),
                Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
                Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
            var color = AccentColorHelper.GetAccentColor(pixelData.DetachPixelData(), (int)decoder.PixelWidth, (int)decoder.PixelHeight);
            AccentColorHelper.ChangeAppAccentColor(color);
        }
        catch { }
    }


    private async void BackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".webp");
        picker.SuggestedStartLocation = PickerLocationId.PicturesLibrary;
        InitializeWithWindow.Initialize(picker, MainWindow.Current.WindowHandle);

        var file = await picker.PickSingleFileAsync();
        if (file is null)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(_pathService.BackgroundDirectory);
            string dest = Path.Combine(_pathService.BackgroundDirectory, "custom_bg" + Path.GetExtension(file.Name));
            using (var src = await file.OpenStreamForReadAsync())
            using (var dst = File.Create(dest))
            {
                await src.CopyToAsync(dst);
            }
            _pathService.SetBackgroundPath(dest);
            LoadBackground();
            StatusText.Text = "背景已更新。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"設定背景失敗：{ex.Message}";
        }
    }

    #endregion



    #region 遊戲目錄

    private void TryRestoreLastGameDir()
    {
        string? last = _pathService.GetLastGameDir();
        if (string.IsNullOrEmpty(last) || !_pathService.IsValidGameDirectory(last))
        {
            return;
        }
        ApplyGameDir(last);
        StatusText.Text = "已還原上次選擇的遊戲目錄。";
    }


    private void ApplyGameDir(string path)
    {
        _gameDir = path;
        _localVersion = _pathService.ReadLocalVersion(path) ?? "未知";
        _pendingUpdate = null;

        VersionText.Text = $"本地版本：{_localVersion}";
        PathText.Text = path;
        CheckUpdateButton.IsEnabled = true;
        RepairButton.IsEnabled = true;
        UpdateButton.IsEnabled = false;
    }


    private async void SelectDirButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, MainWindow.Current.WindowHandle);

        var folder = await picker.PickSingleFolderAsync();
        if (folder is null)
        {
            return;
        }
        string path = folder.Path;
        if (!_pathService.IsValidGameDirectory(path))
        {
            StatusText.Text = "此目錄不像是有效的 DBOZero 遊戲目錄（缺少 version.txt / pack / 主程式）。";
            CheckUpdateButton.IsEnabled = false;
            RepairButton.IsEnabled = false;
            UpdateButton.IsEnabled = false;
            return;
        }
        ApplyGameDir(path);
        _pathService.SetLastGameDir(path);
        StatusText.Text = "已選擇遊戲目錄，可以檢查更新或修復。";
    }

    #endregion



    #region 檢查／更新／修復（Placeholder 假資料流程）

    private async void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_gameDir is null || _localVersion is null)
        {
            return;
        }
        SetBusy(true);
        StatusText.Text = "正在檢查版本…";
        UpdateButton.IsEnabled = false;
        _pendingUpdate = null;
        try
        {
            var info = await _versionChecker.CheckAsync(_localVersion);
            if (string.Equals(info.Version, _localVersion, StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = $"目前已是最新版本（{info.Version}）。\n{info.ReleaseNotes}";
            }
            else
            {
                _pendingUpdate = info;
                string sizeHint = info.ForceFullUpdate
                    ? FormatSize(info.FullPackageSize)
                    : FormatSize(info.DiffPackageSize ?? info.FullPackageSize);
                StatusText.Text =
                    $"發現新版本 {info.Version}（本地 {_localVersion}）\n" +
                    $"{info.ReleaseNotes}\n" +
                    (string.IsNullOrEmpty(sizeHint) ? "" : $"預估大小：{sizeHint}\n") +
                    (info.ForceFullUpdate ? "將使用完整包更新。" : "將優先使用差分更新。");
                UpdateButton.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = $"檢查失敗：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
        }
    }


    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_gameDir is null || _pendingUpdate is null)
        {
            return;
        }
        SetBusy(true);
        ProgressPanel.Visibility = Visibility.Visible;
        var progress = new Progress<DboUpdateProgress>(OnProgress);
        try
        {
            if (_pendingUpdate.ForceFullUpdate || string.IsNullOrEmpty(_pendingUpdate.DiffPackageUrl))
            {
                await _updateEngine.UpdateFullAsync(_gameDir, _pendingUpdate, progress);
            }
            else
            {
                await _updateEngine.UpdateDiffAsync(_gameDir, _pendingUpdate, progress);
            }
            // 假資料流程結束後把本地版本顯示成遠端版本（真實實作應寫回 version.txt）
            _localVersion = _pendingUpdate.Version;
            VersionText.Text = $"本地版本：{_localVersion}";
            _pendingUpdate = null;
            UpdateButton.IsEnabled = false;
            StatusText.Text = "更新完成（假資料流程）。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"更新失敗：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
            ProgressPanel.Visibility = Visibility.Collapsed;
        }
    }


    private async void RepairButton_Click(object sender, RoutedEventArgs e)
    {
        if (_gameDir is null)
        {
            return;
        }
        SetBusy(true);
        ProgressPanel.Visibility = Visibility.Visible;
        var progress = new Progress<DboUpdateProgress>(OnProgress);
        try
        {
            var demoManifest = PlaceholderUpdateEngine.CreateDemoManifest();
            await _updateEngine.RepairAsync(_gameDir, demoManifest, progress);
            StatusText.Text = "修復完成（假資料流程）。";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"修復失敗：{ex.Message}";
        }
        finally
        {
            SetBusy(false);
            ProgressPanel.Visibility = Visibility.Collapsed;
        }
    }


    private void OnProgress(DboUpdateProgress p)
    {
        ProgressBar.Value = p.Percent;
        ProgressPercentText.Text = $"{p.Percent:0}%";
        StatusText.Text = p.Message ?? p.Stage.ToString();
        ProgressDetailText.Text = p.CurrentFile ?? "";
    }


    private void SetBusy(bool busy)
    {
        SelectDirButton.IsEnabled = !busy;
        CheckUpdateButton.IsEnabled = !busy && _gameDir is not null;
        RepairButton.IsEnabled = !busy && _gameDir is not null;
        BackgroundButton.IsEnabled = !busy;
        UpdateButton.IsEnabled = !busy && _pendingUpdate is not null;
    }


    private static string FormatSize(long? bytes)
    {
        if (bytes is null or <= 0)
        {
            return "";
        }
        double v = bytes.Value;
        string[] units = ["B", "KB", "MB", "GB"];
        int i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return $"{v:0.##} {units[i]}";
    }

    #endregion

}
