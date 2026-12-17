# Louisa Wi-Fi for Windows（開發中）

Mac 版 [Louisa Wi-Fi](../README.md) 的 Windows 調整：走進路易莎，Windows 筆電自動連上 Wi-Fi。[密碼規則](../README.md#密碼規則)、[門市資料](../README.md#門市資料)與連線統計都和 Mac 版相同。程式在 [`src/`](src/)，測試在 [`tests/`](tests/)。

需要 Windows 10 2004（build 19041）或更新版本。

## 安裝

> 📝 合併並發版後，Releases 才會有 Windows zip；在此之前請[從原始碼安裝](#從原始碼安裝或更新)。

從 [Releases](https://github.com/madeyexz/louisa-wifi/releases/latest) 下載 `LouisaWiFi-windows-x64.zip`（ARM 電腦用 `-arm64`），解壓縮到例如 `%LOCALAPPDATA%\Programs\LouisaWiFi\` 後執行 `LouisaWiFi.exe`，不需安裝 .NET。目前沒有程式碼簽章，SmartScreen 出現時請按「其他資訊」→「仍要執行」。

### 從原始碼安裝或更新

需要 .NET 10 SDK。在 repo 根目錄執行；已在執行時，先從系統匣 ☕ 選「結束」：

```powershell
$env:ARCHS = "x64"   # ARM 電腦改成 arm64
powershell -ExecutionPolicy Bypass -File windows\build.ps1
$dir = "$env:LOCALAPPDATA\Programs\LouisaWiFi"
New-Item -ItemType Directory -Force $dir | Out-Null
if (Test-Path "$dir\LouisaWiFi.exe") { Copy-Item "$dir\LouisaWiFi.exe" "$dir\LouisaWiFi.old.exe" -Force }
Copy-Item "windows\build\$env:ARCHS\LouisaWiFi.exe" $dir -Force
Start-Process "$dir\LouisaWiFi.exe"
```

請固定放在同一個位置，否則「登入時開啟」會失效。新版有問題時，選「結束」後把 `LouisaWiFi.old.exe` 複製回 `LouisaWiFi.exe`。

## 怎麼用

點系統匣的 ☕（左右鍵皆可）開啟選單，項目與 Mac 版相同，「自動連線」預設開啟。另有：

- **搜尋門市…**：直接打字，↑／↓ 選擇，Enter 連線。空白時先列附近 5 家，再列連過的門市。不常見的 Wi-Fi 名稱可填在下方「Wi-Fi 名稱（選填）」。
- **擴大嘗試其他路易莎 Wi-Fi**：關閉／10 分鐘／1 小時，標題顯示剩餘分鐘。
- **暫停這次嘗試**：連線中才出現。
- **用定位找新門市**：預設關閉。

要隱藏圖示，把它拖進工作列的 ^ 溢位區即可。

## 自動連線怎麼運作

只在 App 執行時運作，與 Windows 的「在範圍內時自動連線」無關，App 也不會變更那個設定。

先選網路（找到就停）：

1. `LouisaCoffee`、`Louisa`、`Louisa Coffee`。
2. 連過的基地台，不論名稱（只用該門市的密碼）。
3. 名稱像路易莎的（例如 `LOUISA COFFEE2`）：平常只通知；點通知等於開啟「擴大嘗試」10 分鐘，期間會在背景自動嘗試。

再選密碼：已記住的基地台優先；新門市則在開啟「用定位找新門市」時先試 5 公里內最近 3 家（只採用 5 分鐘內、誤差小於 500 公尺的位置），再試最近去過與最常去的各 3 家。

- 附近沒有路易莎 Wi-Fi 時，每次離線只通知一次，點通知開啟「搜尋門市」。
- 都失敗時通知你手動選店，並對該基地台暫停 10 分鐘，與 Mac 版相同。
- 「暫停這次嘗試」會停止嘗試、還原 Wi-Fi 設定，並暫停自動連線 10 分鐘；手動選店不受影響。
- 手動連上第 1 類網路時，若尚未記住基地台，會顯示「尚未辨識門市」。點通知選店即可記住，不會重新連線。名稱相似的網路只有在記住基地台後才會計入門市統計。
- 不會切換已可上網的連線；Windows 正在連其他網路時只通知，點通知才會改連路易莎。

App 會把要嘗試的密碼寫進 Windows 的 Wi-Fi 設定檔，連線失敗時嘗試還原。若還原失敗，App 會保留原本的連線結果，並將還原錯誤寫入記錄檔。只支援 WPA3 的基地台會寫成 WPA3 設定檔。請只在你有權使用的網路上測試。

## 定位權限

較新的 Windows 沒有定位權限時，也不准掃描 Wi-Fi 基地台。App 平常只讀取權限狀態，只有在需要位置時才向 Windows 要求（「用定位找新門市」、「連線到最近的門市」）。

Windows 會把讀取基地台記成一次位置存取，所以已辨識門市或連著其他 Wi-Fi 時，App 只在網路變動、睡眠喚醒或你操作選單時才重新確認。未連上或尚未辨識時，App 通常每 15 秒檢查一次。若找不到路易莎 Wi-Fi，至少等 1 分鐘才會再自動掃描。手動連線不必等。權限不足時，需要掃描的選單項目會變灰，點了會說明原因；可從「定位權限設定…」調整。

## 命令列

再次執行時，指令會轉交給執行中的程式，結果以通知顯示：

```powershell
LouisaWiFi.exe --nearest            # 連線到最近的門市
LouisaWiFi.exe --connect 金城延和   # 連線到指定門市
LouisaWiFi.exe --stats              # 開啟連線統計
LouisaWiFi.exe --update             # 檢查更新
LouisaWiFi.exe --show               # 顯示目前狀態
```

## 更新與資料

- 從 Releases 安裝的版本每 6 小時檢查一次新版，從選單最上方更新。下載檔會以 GitHub 提供的 SHA-256 驗證；新版無法啟動時自動還原。放在無法寫入的位置（如 Program Files）時只開啟下載頁；開發中的建置不會替換自己。
- 資料在 `%LOCALAPPDATA%\LouisaWiFi\`：`learned.json`（已學習的基地台）、`usage.json`（統計，格式與 Mac 版相同）、`LouisaWiFi.log`（不含密碼、基地台與座標）。手動輸入的密碼以 Windows DPAPI 保護。檔案損毀時改名為 `*.bad` 保留並通知。

## 與 Mac 版的比較

**相同**：門市資料與候選密碼、依基地台記住門市、失敗暫停 10 分鐘、不打斷已可上網的連線、選單選店與用密碼連線、沒有電話的門市開啟「輸入密碼…」、連線統計、登入時開啟、自動更新。

| 項目 | Mac 版 | Windows 版 |
|---|---|---|
| 檢查時機 | Wi-Fi 變動與每 15 秒 | 辨識門市後只在網路變動時檢查（Windows 把讀取基地台記成位置存取） |
| 找新門市 | 定位找最近 3 家 | 預設試去過的門市；定位需開啟，並排除不準的位置（手機熱點常回報錯誤位置） |
| Wi-Fi 名稱 | `LouisaCoffee` | 另認得 `Louisa`、`Louisa Coffee`、連過的自訂名稱；像路易莎的名稱需「擴大嘗試」 |
| 密碼儲存 | `learned.json` 明文 | 只存序號；手動輸入的以 DPAPI 保護 |
| 更新驗證 | — | SHA-256 驗證與失敗還原 |
| 新增 | — | 搜尋門市、命令列、暫停這次嘗試 |
| 尚未提供 | 簽章與公證、`louisawifi://`、Raycast、`status.json`、深色模式 | 未簽章（需維護者憑證）；深色模式在 WinForms 仍是實驗功能 |

## 開發

```powershell
dotnet test windows\LouisaWiFi.Windows.slnx                    # 測試
powershell -ExecutionPolicy Bypass -File windows\build.ps1     # 打包 x64 與 arm64 到 windows\build\
```

`build.ps1` 對應 Mac 的 `./build.sh`，可用 `$env:ARCHS` 指定架構、`$env:VERSION` 指定版號。也可以雙擊 `windows\louisawifi.cmd` 建置並啟動。

### 協作與審閱

由貢獻者（[@LIAN26880912](https://github.com/LIAN26880912)）與 GitHub Copilot agent 協作：程式、測試與文件多由 agent 撰寫，貢獻者決定行為並在 Windows 11 到門市實測；commit 附 `Co-authored-by: Copilot`。

- **範圍**：`windows/` 以外只動了 `README.md`（一段連結）、`release.yml`（新增 windows job）與新增的 `windows.yml`。
- **建議審閱重點**：workflow 的權限與觸發條件；`Services/Updater.cs`（網址白名單與 SHA-256）；`Platform/NativeWifiAdapter.cs`、`ProfileXml.cs`（改寫與還原 Wi-Fi 設定檔）；`Services/ConnectionPlanner.cs`（候選門市與密碼）。
- **在 Mac 上審閱**：
  - **Windows CI**：在 `windows-latest` 跑全部測試，並以 `build.ps1` 打包兩種架構（首次貢獻需先「Approve and run」）。
  - 測試以 `FakeWifi`、`FakeLocation` 取代硬體；直接呼叫 Wi-Fi 與定位 API 的只有 `Platform/`，已由貢獻者實測。
  - CI 的 Artifacts 有 `LouisaWiFi-windows`，可在 Windows 11 ARM 虛擬機（Parallels、UTM）執行 `-arm64` 版，但看不到實體 Wi-Fi。
- **已知限制**：arm64 只驗證到能建置；release job 與自動更新只在 fork 上跑過。

### 版本與發佈（維護者）

Windows 與 Mac 共用同一個 tag。`release.yml` 先以唯讀權限呼叫 `windows.yml`，依 tag 的版號測試並打包 x64 和 arm64。兩份 Windows zip 都備妥後，才和 Mac 版、Raycast 腳本一起發佈。若 Windows 建置失敗，兩個平台都不會發佈新版。每週的 `refresh-stores.yml` 也使用相同流程。
