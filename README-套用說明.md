# Starward → DBOZero 更新器 第一階段改造包

分支：`experiment/dbozero`（基於 main 7970990 / 0.19.6）
目標：砍掉米哈遊頁面入口、把 DBOZero 更新邏輯塞進主畫面。**可編譯優先**，Features 程式碼先不刪。

## 套用方式

把 zip 解壓後，裡面的 `src/` 整個覆蓋到你的 clone（`I:\DBOZero-Updater-StarwardUI\Starward`）同名路徑。共 5 個檔案：

| 檔案 | 動作 | 說明 |
|---|---|---|
| `src/Starward/Features/ViewHost/MainView.xaml` | 覆蓋 | 主畫面改 DBOZero 更新頁 |
| `src/Starward/Features/ViewHost/MainView.xaml.cs` | 覆蓋 | 更新頁邏輯（目錄/檢查/更新/修復/背景） |
| `src/Starward/Features/DboZero/DboUpdateService.cs` | 新增 | DBO 更新邏輯（Placeholder 假資料流程） |
| `src/Starward/Features/ViewHost/MainWindow.xaml.cs` | 覆蓋 | 視窗標題改「DBOZero 更新器」、停用 overlay/截圖熱鍵 |
| `src/Starward/App.xaml.cs` | 覆蓋 | 啟動不再跳 Welcome 選資料夾，直接進更新頁 |

不需要改 csproj、不需要新增 NuGet 套件（SDK-style 自動包含新檔案）。

## 編譯與執行

```powershell
cd I:\DBOZero-Updater-StarwardUI\Starward
dotnet build src/Starward/Starward.csproj -c Debug -p:Platform=x64
.\src\Starward\bin\x64\Debug\net11.0-windows10.0.26100.0\win-x64\Starward.exe
```

（NUGET_PACKAGES 已設 `C:\NuGetPackages`，中文使用者名不會再爆 cswinrt 編碼。）

## 預期畫面

- 1200×676 視窗，標題「DBOZero 更新器」，深藍漸層背景（不使用米哈遊素材）。
- 左側 56px 圖示欄只剩兩個入口：**更新**、**關於**。遊戲選擇器、抽卡、戰績、截圖、通行證登入入口全部消失，設定齒輪也隱藏。
- 左上大標題 DBOZero / Nyx 更新器 + 本地版本膠囊；右下毛玻璃卡：遊戲目錄、選擇目錄／檢查更新／修復／背景四個按鈕、進度條+百分比、狀態文字、常駐大「開始更新」按鈕（無待更新版本時停用）。
- 選目錄後記住（`%LocalAppData%\DBOZeroUpdater\`），下次啟動自動還原。背景可換自訂圖，主題色跟著背景擷取（Starward 的 AccentColorHelper）。
- 檢查／更新／修復目前是 **Placeholder 假資料流程**（本地版本非 4.2.0 就提示新版、只跑進度條不動檔案），與 DBOZero-Updater GitHub 版（a1f71cd）行為一致。**你的本地更新器有更新版未推，邏輯若已改，請比對 `DboUpdateService.cs`。**
- 只做更新，不啟動遊戲。

## 改造清單（改了什麼、為什麼）

1. **MainView 整頁換掉**：原版導航（啟動器/截圖/抽卡/工具箱/帳號記錄/千星奇域）+ 通行證 flyout + GameSwitcher + LauncherConfigView 全部移除，換成更新/關於兩入口與 DBO 更新卡。
2. **保留相容空殼**：`Features/GameRecord` 仍引用 `MainView.Current.CurrentPassportUser` 與 `HypLoginAsync()`，第一階段保留回傳 null 的空實作，避免刪入口牽連編譯。UI 上沒有任何登入入口。
3. **背景不用 AppBackground 控制項**：它綁 `CurrentGameId` 會去抓米哈遊線上背景。改用自訂圖 + 漸層預設 + `AccentColorHelper` 擷取主題色。注意 `AppBackground.Current` 之後為 null，只有已無入口的 GameLauncher/BackgroundSwitcher 會碰它，不影響主流程。
4. **啟動流程**：`App.xaml.cs` 原本首次啟動跳 WelcomeWindow 選資料夾；改為自動用 `%LocalAppData%\Starward` 並初始化資料庫/設定，直接進更新頁，不要求選遊戲或登入。
5. **視窗**：標題改 DBOZero 更新器；overlay/截圖熱鍵（44444/44445）改為顯示主視窗。
6. **設定頁**：第一階段隱藏入口（`IsSettingsVisible=False`）。原 SettingPage 幾乎全是米哈遊相關設定，砍不乾淨，第二階段連同 Features 一起清；更新器需要的背景/目錄已在主畫面。

## 第二階段刪檔清單（先不要刪，等第一階段編譯確認）

刪任何一塊都要同步清 `AppConfig.ServiceProvider.cs` 的 DI 註冊（約 50 個）與跨引用，建議一塊一塊刪、每塊編譯一次。

**米哈遊專屬、無入口後可刪：**
`Features/Gacha`、`Features/GameRecord`、`Features/Passport`、`Features/GameSelector`、`Features/GameLauncher`、`Features/GameSetting`、`Features/GameAccount`、`Features/CloudGame`、`Features/Screenshot`、`Features/SelfQuery`、`Features/PlayTime`、`Features/Widget`、`Features/RPC`、`Features/UrlProtocol`、`Features/Overlay`、`Features/GamepadControl`、`Features/Setting`（含 HotkeyManager，MainView 已不再初始化）、`Features/Update`（Starward 自身更新）、`Features/Background` 裡的線上背景部分（AppBackground/BackgroundService/BackgroundSwitcher/BackgroundView*，保留 AccentColorHelper）、`Features/Codec`（影片背景 VP9，隨 AppBackground 一起走）、`Features/ViewHost/WelcomeWindow*`、`SystemTrayWindow*`（若不要托盤）、`src/Starward.Core/HoYoPlay`、`src/Starward.Launcher`、`src/Starward.Setup*`。

**共用、不能直接刪：**
`Features/Background/AccentColorHelper.cs`（主題色）、`Features/ViewHost`（MainWindow/MainView）、`Features/WindowBase.cs`、`Features/DboZero`（新邏輯）、`Helpers`、`Controls`、`Converters`、`Features/Database`（AppConfig 設定儲存還在用）、`src/Starward.GameInstall`（App 啟動有呼叫 GameFileDatabase）、`src/Starward.Language`（Lang 字串被大量保留程式碼引用，清完 Features 後再評估）。

## 編譯風險（Linux 無法編 WinUI，未編譯驗證）

已做：XAML XML 解析、x:Name/Click 事件對照、括號平衡、移除入口路由殘留檢查。最可能出錯的 3 點：

1. **`MainView.xaml` 的 `AccentButtonStyle` / `CustomAcrylicBrush`**：取自 App.xaml 資源，理論上存在；若報 `XamlCompiler error WMC0001` 或資源找不到，把錯誤行貼回來。
2. **`AsRandomAccessStream()` 擴充方法**（主題色擷取）：靠 `using System.IO` 解析，與原版 ScreenshotHelper 用法相同；若報 CS1061，補 `using System.Runtime.InteropServices.WindowsRuntime;`。
3. **`App.xaml.cs` 自動資料夾初始化**：`DatabaseService.SetDatabase` / `GameFileDatabase.SetDatabase` / `SaveConfiguration` 順序照 WelcomeWindow 原流程；若啟動閃退，看 `%LocalAppData%\Starward\log` 的 crash log 貼回來。

編譯成功後你再自己 commit/push `experiment/dbozero` 分支；要我推的話說一聲。
