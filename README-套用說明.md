# Starward → DBOZero 更新器 第二階段：真正刪除米哈遊檔案

分支：`experiment/dbozero`（已套 stage1、編譯成功、主畫面確認）
本階段只刪檔清理，**不改更新邏輯**（DboUpdateService 仍是 Placeholder，真實邏輯下一階段搬）。

## 套用順序（分兩批，每批編過再下一批）

先把 stage1 commit 存檔（bat 會檢查 git 是否乾淨，未 commit 會警告）：

```powershell
cd I:\DBOZero-Updater-StarwardUI\Starward
git add -A
git commit -m "stage1: DBOZero main view"
```

然後在 clone 根目錄依序執行（把解壓出的 `Starward-DBOZero-stage2` 資料夾放在旁邊，用完整路徑跑 bat；bat 以「目前目錄」為 clone 根目錄）：

```powershell
cd I:\DBOZero-Updater-StarwardUI\Starward
<解壓路徑>\Starward-DBOZero-stage2\apply-stage2a.bat
```

編譯成功（BUILD OK）後 commit，再跑第二批：

```powershell
git add -A
git commit -m "stage2a: delete miHoYo Features"
<解壓路徑>\Starward-DBOZero-stage2\apply-stage2b.bat
git add -A
git commit -m "stage2b: delete Core/GameInstall/Setup/Launcher"
```

每支 bat 會：檢查在 clone 根目錄 → git 未 commit 警告 → 依 `delete-list.txt` 刪檔 → 複製覆蓋檔（清理引用後的完整檔案）→ `dotnet build src/Starward/Starward.csproj -c Debug -p:Platform=x64` → 印結果並 pause。

## 刪了什麼

**2a（約 312 個檔案）**：`Features` 下 Gacha、GameRecord、Passport、SelfQuery、Widget、Screenshot、PlayTime、CloudGame、GameAccount、GameSetting、Overlay、Update、RPC、UrlProtocol、GamepadControl、Codec、Setting、GameLauncher、GameSelector、GameInstall 整個目錄；Background 只保留 `AccentColorHelper.cs` + `AccentColorChangedMessage.cs`；ViewHost 的 WelcomeWindow、BlankPage 與 5 個訊息類；`GameFeatureConfig.cs`、`PageBase.cs`、`Controls/CachedImage.cs`。

**2b（約 416 個檔案）**：整個 `Starward.Core`、`Starward.GameInstall`、`Starward.Setup.Core`、`Starward.Setup`、`Starward.Launcher` 專案 + `Helpers/GPUInfoHelper.cs`。刪完 `src` 只剩 `Starward`、`Starward.Language`、`logo.ico`。

**保留**：主畫面（MainView/MainWindow/SystemTray）、DboZero、Database、AccentColorHelper、WindowBase、ContentDialogBase、Helpers/Controls/Converters、Language（Lang 字串仍被主視窗引用，之後再評估）。

## 覆蓋檔（引用清理）

兩批共用同一組最終版覆蓋檔（先套哪批都不會引用已刪型別）：

- `AppConfig.ServiceProvider.cs`：DI 註冊從約 50 個清到只剩 logging/http/cache 基礎設施
- `App.xaml.cs`：移除 Widget 通行證登入訊息、手把還原、GameFileDatabase 初始化
- `Program.cs`：移除 rpc/playtime/startgame/url-protocol 啟動參數處理
- `MainView.xaml.cs`：移除 Passport 相容空殼
- `MainWindow.xaml.cs`：移除 GameStarted/StartGameAction 處理
- `SystemTrayWindow.xaml.cs`：移除 Setting using
- `App.xaml`：移除 GameLauncher 的 CompactCheckBoxStyle 資源字典
- `AppConfig.Setting.cs`：只留 CloseWindowOption + 設定讀寫方法（米哈遊設定項全刪）
- `AppConfig.Configuration.cs`：移除 GameInstall/Setup.Core 引用，InstallType enum 搬進來保留
- `DapperSqlMapper.cs` / `DatabaseService.cs`：移除 GameRecord/GameBiz 的 Dapper handler（SQL 建表字串保留，不影響編譯，舊資料庫相容）
- `Starward.csproj`：移除 Core/GameInstall/Setup.Core 專案引用，補 `Starward.SharpSevenZip` 套件引用（DatabaseService 備份壓縮要用，原本靠 GameInstall 專案傳遞）
- `Starward.slnx`：只剩 Starward + Starward.Language 兩個專案

## 預期結果

- 畫面與 stage1 完全一樣（更新/關於兩入口、右下更新卡）。
- 警告從 76 個大幅減少：IL2026 警告大多來自已刪的 Gacha/GameRecord/Passport 等檔案，預期剩個位數到十幾個（Database/AppConfig 的 JSON 與 TypeDescriptor 類可能還在）。把實際警告數回報給我當驗收。
- 之後接真實更新邏輯時，DI 註冊加回 `AppConfig.ServiceProvider.cs` 的 ConfigServiceCollection。

## 編譯風險（Linux 無法編 WinUI，未編譯驗證）

已做：刪檔清單與 repo 結構對照、刪除後引用閉包 grep（保留檔不再引用已刪命名空間）、覆蓋檔 XAML/XML 解析、C# 括號平衡、bat 純 ASCII 檢查。最可能出錯的 3 點：

1. **傳遞套件引用**：某個保留檔用了原本靠 Core/GameInstall 傳遞進來的套件（SharpSevenZip 已補）。若報 CS0246 找不到型別，把錯誤貼回來，補 PackageReference 即可。
2. **XAML 資源**：App.xaml 的 Emoji BitmapImage 還在（Assets 套件還在，不影響）；若報 WMC0001 資源/型別找不到，貼錯誤行。
3. **Language 專案**：Lang 字串保留原樣；若某個 Lang key 在 Designer 裡不存在會報 CS0117，貼回來改字串即可。

編譯成功後自己 commit/push `experiment/dbozero`；要我推的話說一聲。
