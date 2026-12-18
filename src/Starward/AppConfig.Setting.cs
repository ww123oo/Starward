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
        try
        {
            string cacheKey = $"{key}{gameId}";
            string? val = value?.ToString();
            if (_settingCache.TryGetValue(cacheKey, out string? cacheValue) && cacheValue == val)
            {
                return;
            }
            _settingCache[cacheKey] = val;
            using var dapper = DatabaseService.CreateConnection();
            dapper.Execute("INSERT OR REPLACE INTO Setting (Key, GameId, Value) VALUES (@key, @gameId, @val);", new { key, gameId, val });
        }
        catch { }
    }


    public static void DeleteAllSettings()
    {
        try
        {
            using var dapper = DatabaseService.CreateConnection();
            dapper.Execute("DELETE FROM Setting WHERE TRUE;");
        }
        catch { }
    }


    public static void ClearCache()
    {
        _settingCache.Clear();
    }


    #endregion


}
