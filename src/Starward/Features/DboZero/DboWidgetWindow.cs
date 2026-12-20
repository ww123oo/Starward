using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using Windows.Graphics;
using Windows.UI;

namespace Starward.Features.DboZero;

/// <summary>
/// 第五階段 B：桌面小工具（code-only WinUI Window，無 XAML）。
/// 260x120、永遠置頂、不可縮放/最大化；關閉按鈕只隱藏不銷毀。
/// 內容由 MainView 以 UpdateText 推送（例如時數/更新狀態）。
/// </summary>
public sealed class DboWidgetWindow : Window
{

    private static DboWidgetWindow? _instance;

    private static string _pendingText = "尚未有資料";

    private readonly TextBlock _contentText;


    public DboWidgetWindow()
    {
        Title = "DBOZero 小工具";

        // 第十一階段：小工具跟隨設定主題（auto 跟隨 Windows）
        string dboTheme = "";
        try { dboTheme = (AppConfig.DboTheme ?? "").Trim().ToLowerInvariant(); } catch { }
        bool light = dboTheme == "light"
            || (dboTheme == "auto" && Application.Current.RequestedTheme == ApplicationTheme.Light);
        var titleBrush = new SolidColorBrush(light ? Color.FromArgb(0xFF, 0x16, 0x20, 0x2E) : Colors.White);
        var contentBrush = new SolidColorBrush(light ? Color.FromArgb(0xE6, 0x2A, 0x36, 0x48) : Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
        var rootBrush = new SolidColorBrush(light ? Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xCC, 0x1B, 0x1B, 0x1F));

        var titleText = new TextBlock
        {
            Text = "DBOZero 小工具",
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = titleBrush,
        };
        _contentText = new TextBlock
        {
            Text = _pendingText,
            FontSize = 13,
            Foreground = contentBrush,
            TextWrapping = TextWrapping.Wrap,
        };

        var panel = new StackPanel
        {
            Spacing = 6,
            Children = { titleText, _contentText },
        };
        var root = new Grid
        {
            // 半透明底，顏色依主題（見上方 rootBrush）
            Background = rootBrush,
            Padding = new Thickness(14, 10, 14, 12),
            Children = { panel },
        };
        Content = root;

        // 自訂標題列拖曳區：整個 root 可拖曳移動視窗
        try
        {
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(root);
        }
        catch
        {
            // 做不到就留系統標題列（標題列本身可拖曳）
        }

        AppWindow.Resize(new SizeInt32(260, 120));
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }

        // 關閉只隱藏，單例保留，下次 Toggle 直接再顯示
        AppWindow.Closing += (_, args) =>
        {
            args.Cancel = true;
            AppWindow.Hide();
        };
    }


    /// <summary>顯示/隱藏切換（單例，首次呼叫才建立）。</summary>
    public static void Toggle()
    {
        try
        {
            _instance ??= new DboWidgetWindow();
            if (_instance.AppWindow.IsVisible)
            {
                _instance.AppWindow.Hide();
            }
            else
            {
                _instance.AppWindow.Show();
                _instance.Activate();
            }
        }
        catch
        {
            // 小工具建立失敗不拖垮主程式
        }
    }


    /// <summary>更新小工具內容文字；跨執行緒呼叫會切回 UI 執行緒。未建立時先存著。</summary>
    public static void UpdateText(string text)
    {
        _pendingText = text ?? string.Empty;
        DboWidgetWindow? instance = _instance;
        if (instance is null)
        {
            return;
        }
        try
        {
            if (instance.DispatcherQueue.HasThreadAccess)
            {
                instance._contentText.Text = _pendingText;
            }
            else
            {
                instance.DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        instance._contentText.Text = _pendingText;
                    }
                    catch
                    {
                    }
                });
            }
        }
        catch
        {
        }
    }

}
