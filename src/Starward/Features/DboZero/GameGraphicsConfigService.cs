using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Starward.Features.DboZero;

/// <summary>
/// 第九階段 C：遊戲圖形設定（解析度／視窗模式）偵測與編輯。
///
///
/// 1. 官方啟動器 userPrefs.json（%LOCALAPPDATA%\DBOZero\userPrefs.json）：
/// 本專案已實證只讀寫過 clientArch（GameService.ReadLauncherArch / WriteLauncherArch）。
/// 其餘鍵是否存在圖形設定未知 → 本服務只做唯讀摘要（列全部鍵、遮罩疑似帳號值），絕不寫入未知鍵。
/// 2. 遊戲目錄 ConfigOptions.xml：已實證是 localize 語言指向（HanhuaService），不是圖形設定 → 只列出、不碰。
/// 3. 經典 DBO / DBOG 客戶端：圖形設定在遊戲目錄 user\SystemEnv.txt，格式為
/// `VIDEO_WIDTH = 1920;` / `VIDEO_HEIGHT = 1080;` / `WINDOW_MODE = true;`
/// （DBOG 論壇公開教學，forum.dboglobal.to）。DBOZero 為同一客戶端血統
/// （DboClient.exe → DBOZeroX64/X32.exe），但 Nyx 客戶端是否仍用此檔未經實機驗證。
///
///
/// 只有在實機上真的找到 SystemEnv.txt、且檔內確實含有 VIDEO_WIDTH / VIDEO_HEIGHT
/// 兩行符合上述格式時，才允許改寫這三個鍵；找不到或格式不符一律唯讀顯示、標明待提供樣本。
/// 改寫前必備份（同目錄.bak-時間戳），只替換值 token、其餘位元組原封不動，
/// 遊戲或官方啟動器執行中拒絕寫入（避免被覆寫）。
/// </summary>
public static class GameGraphicsConfigService
{
/// <summary>候選設定檔種類。</summary>
public enum CandidateKind
{
/// <summary>user\SystemEnv.txt 或根目錄 SystemEnv.txt（經典 DBO 圖形設定，待實機驗證）。</summary>
SystemEnv,
/// <summary>官方啟動器 userPrefs.json（已知 clientArch，其餘鍵未知，唯讀）。</summary>
LauncherPrefs,
/// <summary>ConfigOptions.xml（已知為 localize，非圖形設定，唯讀列出）。</summary>
ConfigOptionsXml,
/// <summary>關鍵字掃描命中的其他小檔（未知格式，唯讀）。</summary>
UnknownKeywordHit,
}

/// <summary>一個候選設定檔的偵測結果（唯讀資訊，可直接顯示）。</summary>
public sealed class Candidate
{
public string Path { get; init;} = "";
public CandidateKind Kind { get; init;}
public bool Exists { get; init;}
public long SizeBytes { get; init;}
public DateTime? LastWriteLocal { get; init;}
/// <summary>一行摘要（解析結果或未找到原因）。</summary>
public string Summary { get; init;} = "";
/// <summary>是否通過證據門檻、可安全改寫（僅 SystemEnv 且格式吻合時為 true）。</summary>
public bool Writable { get; init;}
}

/// <summary>SystemEnv.txt 解析出的圖形設定（null 欄位 = 檔內無此鍵）。</summary>
public sealed class GraphicsSettings
{
public string SourcePath { get; init;} = "";
public int? Width { get; init;}
public int? Height { get; init;}
/// <summary>true = 視窗模式，false = 全螢幕，null = 檔內無 WINDOW_MODE。</summary>
public bool? WindowMode { get; init;}
/// <summary>檔內全部 KEY = value; 條目（顯示用，順序同檔案）。</summary>
public IReadOnlyList<KeyValuePair<string, string>> Entries { get; init;} =
Array.Empty<KeyValuePair<string, string>>();
}

// 經典 DBO 格式：KEY = value;（等號與分號前後空白可有可無）
private static readonly Regex EntryRegex = new(
@"(?m)^[ \t]*([A-Za-z_][A-Za-z0-9_]*)[ \t]*=[ \t]*([^;\r\n]*?)[ \t]*;",
RegexOptions.Compiled);

private static readonly string[] ScanExtensions = { ".txt", ".ini", ".cfg", ".xml", ".json"};
private static readonly string[] ScanKeywords =
{ "VIDEO_", "WINDOW_MODE", "FULLSCREEN", "RESOLUTION", "SCREEN_WIDTH", "SCREEN_HEIGHT"};
/// <summary>已知非圖形設定、掃描時跳過的檔名（log 與版本檔）。</summary>
private static readonly HashSet<string> ScanSkipNames = new(StringComparer.OrdinalIgnoreCase)
{ "dbolog.txt", "version.txt", "dbz_update_err.txt", "background_path.txt", "portable.txt"};

private const long ScanMaxBytes = 256 * 1024;

// ===================== 偵測 =====================

/// <summary>
/// 偵測全部候選設定檔：SystemEnv.txt（user\ 與根目錄）、官方 userPrefs.json、
/// ConfigOptions.xml，外加遊戲目錄與 user\ 下關鍵字掃描命中的未知小檔。
/// 純唯讀，不建立、不修改任何檔案。
/// </summary>
public static IReadOnlyList<Candidate> Detect()
{
var list = new List<Candidate>();
string gameDir = GameService.GameDir;

if (!string.IsNullOrWhiteSpace(gameDir) && Directory.Exists(gameDir))
{
list.Add(ProbeSystemEnv(Path.Combine(gameDir, "user", "SystemEnv.txt")));
list.Add(ProbeSystemEnv(Path.Combine(gameDir, "SystemEnv.txt")));
list.Add(ProbeConfigOptions(Path.Combine(gameDir, "ConfigOptions.xml")));
list.AddRange(ScanUnknown(gameDir));
string userDir = Path.Combine(gameDir, "user");
if (Directory.Exists(userDir))
list.AddRange(ScanUnknown(userDir));
}
else
{
list.Add(new Candidate
{
Path = gameDir?? "",
Kind = CandidateKind.SystemEnv,
Exists = false,
Summary = DboStrings.Get(DboStrings.Keys.GraphicsNoGameDir),
});
}

list.Add(ProbeLauncherPrefs(GameService.LauncherPrefsPath));
return list;
}

/// <summary>目前可安全編輯的圖形設定（通過證據門檻的 SystemEnv.txt）；沒有回 null。</summary>
public static GraphicsSettings? ReadEditable()
{
foreach (var c in Detect())
{
if (c.Kind == CandidateKind.SystemEnv && c.Writable)
return ReadSystemEnv(c.Path);
}
return null;
}

private static Candidate ProbeSystemEnv(string path)
{
if (!File.Exists(path))
return new Candidate { Path = path, Kind = CandidateKind.SystemEnv, Exists = false, Summary = DboStrings.Get(DboStrings.Keys.GraphicsSummaryNotFound)};
var info = new FileInfo(path);
var settings = ReadSystemEnv(path);
bool writable = settings is { Width: not null, Height: not null};
string summary = settings == null
? DboStrings.Get(DboStrings.Keys.GraphicsSummaryUnparsable)
: writable
? DboStrings.Format(DboStrings.Keys.GraphicsSummaryEditableFormat, settings.Width, settings.Height,
settings.WindowMode == true ? DboStrings.Get(DboStrings.Keys.GraphicsWindowMode)
: settings.WindowMode == false ? DboStrings.Get(DboStrings.Keys.GraphicsFullscreen)
: DboStrings.Get(DboStrings.Keys.GraphicsNoWindowModeKeyShort))
: DboStrings.Format(DboStrings.Keys.GraphicsSummaryMissingKeysFormat, settings.Entries.Count);
return new Candidate
{
Path = path, Kind = CandidateKind.SystemEnv, Exists = true,
SizeBytes = info.Length, LastWriteLocal = info.LastWriteTime,
Summary = summary, Writable = writable,
};
}

private static Candidate ProbeConfigOptions(string path)
{
if (!File.Exists(path))
return new Candidate { Path = path, Kind = CandidateKind.ConfigOptionsXml, Exists = false, Summary = DboStrings.Get(DboStrings.Keys.GraphicsSummaryNotFound)};
var info = new FileInfo(path);
return new Candidate
{
Path = path, Kind = CandidateKind.ConfigOptionsXml, Exists = true,
SizeBytes = info.Length, LastWriteLocal = info.LastWriteTime,
Summary = DboStrings.Get(DboStrings.Keys.GraphicsSummaryConfigOptions),
};
}

private static Candidate ProbeLauncherPrefs(string path)
{
if (!File.Exists(path))
return new Candidate { Path = path, Kind = CandidateKind.LauncherPrefs, Exists = false, Summary = DboStrings.Get(DboStrings.Keys.GraphicsSummaryPrefsNotFound)};
var info = new FileInfo(path);
var pairs = SummarizeLauncherPrefs();
string summary = pairs.Count == 0
? DboStrings.Get(DboStrings.Keys.GraphicsSummaryPrefsUnparsable)
: DboStrings.Format(DboStrings.Keys.GraphicsSummaryPrefsFormat, pairs.Count, string.Join("、", pairs.Select(p => p.Key)));
return new Candidate
{
Path = path, Kind = CandidateKind.LauncherPrefs, Exists = true,
SizeBytes = info.Length, LastWriteLocal = info.LastWriteTime, Summary = summary,
};
}

/// <summary>掃描目錄第一層小檔，內容含圖形關鍵字者列為未知候選（唯讀）。</summary>
private static IEnumerable<Candidate> ScanUnknown(string dir)
{
string[] files;
try { files = Directory.GetFiles(dir);}
catch { yield break;}
foreach (string path in files)
{
string name = Path.GetFileName(path);
if (ScanSkipNames.Contains(name)) continue;
if (name.Equals("SystemEnv.txt", StringComparison.OrdinalIgnoreCase)) continue;
if (name.Equals("ConfigOptions.xml", StringComparison.OrdinalIgnoreCase)) continue;
if (!ScanExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
var info = new FileInfo(path);
if (info.Length == 0 || info.Length > ScanMaxBytes) continue;
string? hit = null;
try
{
string text = Encoding.Latin1.GetString(File.ReadAllBytes(path));
hit = ScanKeywords.FirstOrDefault(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));
}
catch {}
if (hit == null) continue;
yield return new Candidate
{
Path = path, Kind = CandidateKind.UnknownKeywordHit, Exists = true,
SizeBytes = info.Length, LastWriteLocal = info.LastWriteTime,
Summary = DboStrings.Format(DboStrings.Keys.GraphicsSummaryKeywordFormat, hit),
};
}
}

// ===================== SystemEnv.txt 讀寫 =====================

/// <summary>解析 SystemEnv.txt；讀不到或非文字回 null。用 Latin1 位元組對映，任何編碼都不丟字。</summary>
public static GraphicsSettings? ReadSystemEnv(string path)
{
try
{
if (!File.Exists(path)) return null;
string text = Encoding.Latin1.GetString(File.ReadAllBytes(path));
var entries = new List<KeyValuePair<string, string>>();
foreach (Match m in EntryRegex.Matches(text))
entries.Add(new KeyValuePair<string, string>(m.Groups[1].Value, m.Groups[2].Value.Trim()));
if (entries.Count == 0) return null;
string? Get(string key) => entries
.FirstOrDefault(e => e.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value;
return new GraphicsSettings
{
SourcePath = path,
Width = int.TryParse(Get("VIDEO_WIDTH"), out int w)? w: null,
Height = int.TryParse(Get("VIDEO_HEIGHT"), out int h)? h: null,
WindowMode = bool.TryParse(Get("WINDOW_MODE"), out bool wm)? wm: null,
Entries = entries,
};
}
catch { return null;}
}

/// <summary>
/// 改寫 SystemEnv.txt 的解析度與視窗模式。證據門檻：檔案須存在且已含
/// VIDEO_WIDTH / VIDEO_HEIGHT 兩鍵（WINDOW_MODE 缺鍵時只改解析度、不新增鍵）。
/// 寫入前備份為同目錄「檔名.bak-時間戳」；只替換值 token，其餘位元組不動。
/// 回傳 false 時 error 為機器可讀原因：game-running / launcher-running /
/// no-file / format-unconfirmed / bad-resolution / 例外訊息。
/// </summary>
public static bool TryWriteSystemEnv(string path, int width, int height, bool? windowMode, out string error, out string backupPath)
{
error = "";
backupPath = "";
if (width < 640 || width > 7680 || height < 480 || height > 4320)
{ error = "bad-resolution"; return false;}
try
{
if (GameService.IsGameRunning) { error = "game-running"; return false;}
if (GameService.LauncherRunning) { error = "launcher-running"; return false;}
if (!File.Exists(path)) { error = "no-file"; return false;}

var current = ReadSystemEnv(path);
if (current is not { Width: not null, Height: not null})
{ error = "format-unconfirmed"; return false;}

byte[] original = File.ReadAllBytes(path);
string text = Encoding.Latin1.GetString(original);
text = ReplaceEntryValue(text, "VIDEO_WIDTH", width.ToString());
text = ReplaceEntryValue(text, "VIDEO_HEIGHT", height.ToString());
if (windowMode.HasValue && current.WindowMode.HasValue)
text = ReplaceEntryValue(text, "WINDOW_MODE", windowMode.Value? "true": "false");

backupPath = path + ".bak-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
File.WriteAllBytes(backupPath, original);

string tmp = path + ".tmp";
File.WriteAllBytes(tmp, Encoding.Latin1.GetBytes(text));
File.Move(tmp, path, true);
return true;
}
catch (Exception ex) { error = ex.Message; return false;}
}

/// <summary>只替換第一個符合 KEY = value; 的 value 部分，保留原空白與分號。</summary>
private static string ReplaceEntryValue(string text, string key, string newValue)
{
var regex = new Regex(
$@"(?m)^([ \t]*{Regex.Escape(key)}[ \t]*=[ \t]*)[^;\r\n]*?([ \t]*;)",
RegexOptions.IgnoreCase);
return regex.Replace(text, m => m.Groups[1].Value + newValue + m.Groups[2].Value, 1);
}

// ===================== 官方 userPrefs.json 唯讀摘要 =====================

/// <summary>
/// 列出官方 userPrefs.json 全部鍵與純量值（唯讀）。疑似帳號／權杖的鍵值遮罩，
/// 避免顯示或回報樣本時外洩。巢狀物件／陣列只標型別不展開。
/// </summary>
public static IReadOnlyList<KeyValuePair<string, string>> SummarizeLauncherPrefs()
{
var result = new List<KeyValuePair<string, string>>();
try
{
string path = GameService.LauncherPrefsPath;
if (!File.Exists(path)) return result;
using var doc = JsonDocument.Parse(File.ReadAllText(path));
if (doc.RootElement.ValueKind!= JsonValueKind.Object) return result;
foreach (var prop in doc.RootElement.EnumerateObject())
{
string value = prop.Value.ValueKind switch
{
JsonValueKind.String => prop.Value.GetString()?? "",
JsonValueKind.Number => prop.Value.GetRawText(),
JsonValueKind.True => "true",
JsonValueKind.False => "false",
JsonValueKind.Null => "(null)",
JsonValueKind.Object => DboStrings.Get(DboStrings.Keys.GraphicsValueObject),
JsonValueKind.Array => DboStrings.Get(DboStrings.Keys.GraphicsValueArray),
_ => DboStrings.Get(DboStrings.Keys.GraphicsValueUnknown),
};
if (LooksSensitive(prop.Name) && value.Length > 0 &&!value.StartsWith("("))
value = "***";
result.Add(new KeyValuePair<string, string>(prop.Name, value));
}
}
catch { /* 解析失敗回已收集部分 */}
return result;
}

private static bool LooksSensitive(string key)
{
string[] hints = { "token", "password", "passwd", "account", "email", "session", "auth", "secret"};
return hints.Any(h => key.Contains(h, StringComparison.OrdinalIgnoreCase));
}
}
