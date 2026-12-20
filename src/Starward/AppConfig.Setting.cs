using Dapper;
using Starward.Features.Database;
using Starward.Features.ViewHost;
using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Starward;

public static partial class AppConfig
{


    #region Static Setting


    /// <summary>
    /// 主窗口关闭选项，隐藏/退出
    /// </summary>
    public static MainWindowCloseOption CloseWindowOption
    {
        get => GetValue<MainWindowCloseOption>();
        set => SetValue(value);
    }


    /// <summary>
    /// DBOZero 主題鏡像（"auto" / "light" / "dark"）。
    /// stage12 主題單一來源：權威值是 AppSettings.Theme（settings.json，
    /// 含 auto 語義）；本 DB 值只是給 MainWindow/DboWidgetWindow 讀的鏡像，
    /// 由 App/MainView 啟動與切換時同步寫入，讀取端（App/MainView 設定頁）
    /// 一律讀 settings.json，不再以本值為準。預設 auto 與 settings.json 一致，
    /// 避免 DB 無值時鏡像誤報 dark 蓋掉 auto。
    /// </summary>
    public static string DboTheme
    {
        get => GetValue("auto") ?? "auto";
        set => SetValue(value);
    }


    /// <summary>
    /// 第五階段：強調色是否跟隨系統，預設 true。
    /// bool 以 ToString 存 "True"/"False"，TypeDescriptor BooleanConverter 可解析回來。
    /// </summary>
    public static bool DboAccentFollow
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    /// <summary>
    /// 第五階段：全域熱鍵（Ctrl+Alt+D/S/U）是否啟用，預設 true。
    /// 啟動時判斷，設定變更需重啟生效。
    /// </summary>
    public static bool DboHotkeyEnabled
    {
        get => GetValue(true);
        set => SetValue(value);
    }

    #endregion



    #region Setting Method


    private static ConcurrentDictionary<string, string?> _settingCache = new();


    public static T? GetValue<T>(T? defaultValue = default, [CallerMemberName] string? key = null)
    {
        return GetValue<T>(defaultValue, key, "");
    }


    public static T? GetValue<T>(T? defaultValue, string? key, string gameId)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return defaultValue;
        }
        if (string.IsNullOrWhiteSpace(UserDataFolder))
        {
            return defaultValue;
        }
        try
        {
            string cacheKey = $"{key}{gameId}";
            if (_settingCache.TryGetValue(cacheKey, out string? value))
            {
                return ConvertFromString(value, defaultValue);
            }
            using var dapper = DatabaseService.CreateConnection();
            value = dapper.QueryFirstOrDefault<string>("SELECT Value FROM Setting WHERE Key=@key AND GameId=@gameId LIMIT 1;", new { key, gameId });
            _settingCache[cacheKey] = value;
            return ConvertFromString(value, defaultValue);
        }
        catch
        {
            return defaultValue;
        }
    }


    private static T? ConvertFromString<T>(string? value, T? defaultValue = default)
    {
        if (value is null)
        {
            return defaultValue;
        }
        var converter = TypeDescriptor.GetConverter(typeof(T));
        if (converter == null)
        {
            return defaultValue;
        }
        return (T?)converter.ConvertFromString(value);
    }


    public static void SetValue<T>(T? value, [CallerMemberName] string? key = null)
    {
        SetValue<T>(value, key, "");
    }


    public static void SetValue<T>(T? value, string? key, string gameId)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(UserDataFolder))
        {
            return;
        }
        string cacheKey = $"{key}{gameId}";
        string? val = value?.ToString();
        bool hadCache = _settingCache.TryGetValue(cacheKey, out string? cacheValue);
        if (hadCache && cacheValue == val)
        {
            return;
        }
        try
        {
            _settingCache[cacheKey] = val;
            using var dapper = DatabaseService.CreateConnection();
            dapper.Execute("INSERT OR REPLACE INTO Setting (Key, GameId, Value) VALUES (@key, @gameId, @val);", new { key, gameId, val });
        }
        catch
        {
            // stage12：DB 寫入失敗要回滾快取，否則快取與 DB 不一致，
            // 且下次同值 SetValue 會因快取相等直接跳過、永遠寫不進 DB。
            if (hadCache)
            {
                _settingCache[cacheKey] = cacheValue;
            }
            else
            {
                _settingCache.TryRemove(cacheKey, out _);
            }
        }
    }


    public static void DeleteAllSettings()
    {
        try
        {
            using var dapper = DatabaseService.CreateConnection();
            dapper.Execute("DELETE FROM Setting WHERE TRUE;");
        }
        catch { }
        finally
        {
            // stage12：刪 DB 後必須清快取，否則 GetValue 繼續回舊值
            // （重置設定後主題/熱鍵等仍是舊的，直到重啟）。
            _settingCache.Clear();
        }
    }


    public static void ClearCache()
    {
        _settingCache.Clear();
    }


    #endregion


}
