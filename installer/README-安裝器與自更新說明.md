# DBOZero-Next：安裝器與自更新說明（stage13 改名）

本包做兩件事：

1. **自更新實際安裝**：`SelfUpdateService` 查 GitHub Release（含預覽通道）、
   下載、校驗、關閉自身→替換→重啟，失敗自動回復備份。
2. **安裝器專案**：`publish.bat` 產出自包含 win-x64 資料夾版＋自更新 zip，
   Inno Setup 腳本打包成 per-user 安裝器。

## 檔案一覽

| 檔案 | 用途 |
|---|---|
| `src/Starward/Features/DboZero/SelfUpdateService.cs` | 自更新服務（stage9 已整合進主畫面關於分類） |
| （已整合） | App 攔截 `--apply-update`、MainView「檢查並安裝更新」按鈕/對話框已在 stage9 包內完成，不需手動貼片段 |
| `installer/publish.bat` | `dotnet publish` 自包含 win-x64，產 zip＋.sha256 |
| `installer/DBOZero-Next.iss` | Inno Setup 腳本（繁中、桌面/開始選單捷徑、解除安裝、保留資料） |
| `installer/build-installer.bat` | publish＋ISCC 一鍵產 Setup exe＋.sha256 |
| `installer/tools/update-helper.ps1` | 手動回復工具（更新中斷、程式開不起來時還原備份） |
| `apply-stage9.bat`（包根目錄） | 把 stage9 全部檔案（含 installer\）複製進 clone 並編譯驗證 |

## 前置需求

- .NET SDK（與現有 clone 相同，net11）。
- **Inno Setup 6.3 以上**（免費）：https://jrsoftware.org/isdl.php
  - 繁中介面需要 `ChineseTraditional.isl`：新版 Inno Setup 6 已內含；
    若編譯時找不到，從 https://jrsoftware.org/files/istrans/ 下載繁中語言檔
    放進 Inno Setup 的 `Languages\` 資料夾，或把 `.iss` 的 `[Languages]`
    改用 `compiler:Default.isl`（英文安裝介面，程式本體仍是繁中）。
- `NUGET_PACKAGES` 放純英文路徑（Windows 使用者名含中文時 cswinrt 會爆）：
  `setx NUGET_PACKAGES C:\NuGetPackages`（publish.bat 未設定時會先用此路徑跑當次）。

## 編譯安裝器

在 Starward clone 根目錄（或 `installer\` 資料夾）執行，版本號不要加 `v`，
核心必須三段數字（`1.7.0`、`1.7.0-preview.2` 皆可）：

```
installer\build-installer.bat 1.7.0
```

產出位置（clone 根目錄 `artifacts\`）：

| 產物 | 用途 |
|---|---|
| `DBOZero-Next-Setup-1.7.0.exe`（＋`.sha256`） | 給人下載安裝的安裝器；也是自更新可用的 asset |
| `DBOZero-Next-1.7.0-win-x64.zip`（＋`.sha256`） | 自更新優先使用的 asset（exe 在 zip 根層） |
| `publish\win-x64\` | 資料夾版 payload（Inno 打包來源，也可直接解壓免安裝執行） |

只產 payload/zip 不打包安裝器：`installer\publish.bat 1.7.0`。
單檔版實驗：`installer\publish.bat 1.7.0 single`——WinUI 3 單檔有資源（PRI）
與原生 dll 解壓的已知問題，**不建議**，產出不進安裝器也不進自更新，預設資料夾版。

### publish 參數說明

- `--self-contained true -r win-x64`：目標電腦不需先裝 .NET。
- `-p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true`：
  unpackaged WinUI 3 並把 Windows App SDK runtime 一起帶著，
  目標電腦不需另裝 Windows App Runtime。若 csproj 已有不同設定，
  以編譯結果為準並回報（這兩個參數是本包的假設，未在 Windows 驗證）。
- `-p:PublishTrimmed=false`：WinUI/反射情境裁剪風險高，不裁。
- 版本寫入 `Version/AssemblyVersion/FileVersion/InformationalVersion`：
  自更新靠 `InformationalVersion` 跟 Release tag 比較，**發版版本必須對齊**。

## 安裝行為（Inno）

- **Per-user 安裝**到 `%LOCALAPPDATA%\Programs\DBOZero-Next`，不跳 UAC；
  這也是自更新能原地替換檔案的前提（裝到 Program Files 會讓 zip 自更新失效）。
- 桌面捷徑（安裝時可取消勾選）、開始選單捷徑＋解除安裝捷徑。
- 解除安裝只移除程式檔與捷徑，**保留使用者資料**：
  `%LOCALAPPDATA%\DBOZeroLauncher\`（設定、更新暫存/備份）、
  `%LOCALAPPDATA%\Starward\`（AppConfig/資料庫）、安裝目錄旁的便攜 `data\`。
  要完全清掉請手動刪這三處。
- 開機自啟（HKCU Run）與 `dbozero://` 協定由程式自己管理，安裝器不寫，
  避免跟設定頁開關狀態打架。
- 安裝器**未簽章**：首次執行 SmartScreen 會警告（「其他資訊→仍要執行」）。
  之後買/申請程式碼簽章憑證時，在 `.iss` 取消註解 `SignTool` 兩行即可。
- 為什麼不用 MSIX：MSIX 需要受信任的簽章憑證（自簽憑證要使用者手動信任，
  或上架 Microsoft Store）、有 package identity 與自己的更新通道，
  跟「GitHub Release 自更新＋原地替換」的設計衝突，且 unpackaged WinUI
  轉 MSIX 要改專案型態。Inno per-user 方案不需憑證即可運作，優先採用。

## 自更新流程

```
按「檢查並安裝更新」
  → CheckAsync：正式通道查 releases/latest；預覽通道查 releases 清單（含 prerelease，取版本最高者）
  → 查不到（私人儲存庫/無 Release/未授權）誠實顯示，不假裝已是最新
  → 發現新版：確認對話框（版本/通道/檔名/大小）
  → DownloadAsync：下載到 %LOCALAPPDATA%\DBOZeroLauncher\updates\<tag>\
      校驗大小＋SHA-256（GitHub asset digest 優先，其次 .sha256/SHA256SUMS 附檔；
      不符刪檔中止；無雜湊明示未校驗並二次確認）
  → PrepareInstall：
      zip → 解壓 staging、驗證含 DBOZero-Next.exe、寫 manifest
      Setup exe → 產生 update-helper.bat
  → 最後確認 → LaunchInstaller → 程式關閉自身
  → helper 等舊程序結束：
      zip → staging 新版 exe 以 --apply-update 備份舊版（保留 data\）→替換→重啟
            失敗自動回復備份並重啟舊版；log 在 updates\<tag>\apply-update.log
      Setup → bat 靜默安裝（/VERYSILENT）→ Inno 重啟新版；失敗 bat 重啟舊版
```

asset 挑選規則：`*-win-x64.zip` > 其他 zip > `*Setup*.exe`/`*Installer*.exe`；
排除 arm64/x86、symbols/source、.sha256 等附檔。單一非 Setup 的 exe 不視為
可安裝（資料夾版缺 dll，只換 exe 會壞）。下載只接受 https 且主機在
github.com / objects.githubusercontent.com / release-assets.githubusercontent.com
允許清單內；zip 解壓防路徑穿越；不自動降版（目前版本比通道最新版新時只提示）。

## 發版清單（GitHub Release）

1. `installer\build-installer.bat <版本>`（版本與 tag 對齊：tag `v1.7.0` ↔ `1.7.0`；
   預覽版 tag `v1.7.0-preview.2` 並在 GitHub 勾選 **pre-release**）。
2. Release 附上四個檔案：Setup exe、Setup exe.sha256、win-x64 zip、zip.sha256。
3. 儲存庫若為私人：未授權的自更新查不到 Release（會誠實顯示查不到）；
   要讓自更新生效，儲存庫需公開，或之後另做帶 token 的查詢（本包不內嵌任何 token）。
4. 首次發版前先用一個 prerelease 測完整流程（見 stage9 README 實測清單），
   再發正式版。`AppId`（.iss 內 GUID）首次發版後**永遠不要改**。

## 更新中斷的手動回復

程式開不起來時，先看 `%LOCALAPPDATA%\DBOZeroLauncher\updates\<tag>\apply-update.log`；
還原最近備份：

```
powershell -ExecutionPolicy Bypass -File installer\tools\update-helper.ps1 -RestoreLatest
```

（備份在 `updates\<tag>\backup\`；`data\` 與 %LOCALAPPDATA% 資料全程不動。
確認新版正常後可手動清掉 `updates\` 下舊 tag 資料夾，或呼叫
`SelfUpdateService.CleanupOldUpdates()`。）

## 已知限制

- 本包在 Linux 產出，未在 Windows 編譯/實測；publish 參數、Inno 腳本、
  `--apply-update` 替換流程都需在你的 Windows 上驗證一次（清單見 stage9 README 實測清單）。
- 目前版本來源是組件 `InformationalVersion`：若 csproj 的 `Version` 與
  DBOZero-Updater 的 tag 體系（1.6.x）不一致，比較結果會失準——
  publish.bat 已把版本寫入組件，日常 Debug 建置的版本顯示可能與發版不同。
- GitHub API 未授權限流（每 IP 每小時 60 次）：頻繁按檢查可能被限流，
  訊息會明示，稍後再試即可。
- 安裝目錄不可寫時 zip 自更新會拒絕執行並引導手動跑 Setup，不會嘗試提權。
