# KeyDeck 发布指南（GitHub）

## 0. 仓库

单仓库 **KeyDeck** 同时包含 Windows 桌面端、网页控制台和可选的 Android 客户端。
仓库必须是**公开**的，否则程序内置的“检测更新”读不到 Release。
如果你使用别的 GitHub 用户名或仓库名，需要同步修改：

- `windows/DeskLink.Win/MainForm.cs` 里的 `UpdateApiUrl`
- `README.md` 里的仓库链接

## 1. 构建

### Windows（本仓库）

```powershell
powershell -ExecutionPolicy Bypass -File windows\DeskLink.Win\build.ps1
```

输出 `dist\KeyDeck.exe`、`dist\KeyDeck.Headless.exe`。

需要 Roslyn 版 `csc.exe`（VS 2022 / Build Tools / Developer Command Prompt）；
找不到时设置 `$env:CSC` 指向对应的 `MSBuild\Current\Bin\Roslyn\csc.exe`。

### Android

```powershell
powershell -ExecutionPolicy Bypass -File android\DeskLinkAndroid\install-sdk.ps1
$env:ANDROID_HOME = "$env:LOCALAPPDATA\Android\Sdk"
$env:JAVA_HOME = "C:\Program Files\Java\jdk-17"   # 按实际 JDK 修改
$env:DESKLINK_PYTHON = "python"
powershell -ExecutionPolicy Bypass -File android\DeskLinkAndroid\build-apk.ps1
```

输出 `dist\KeyDeck-android.apk`。

## 1.1 网页文件

网页源码以仓库根目录的 `web/index.html` 为准；`windows/DeskLink.Win/web/index.html` 是兼容副本，
`build.ps1` 会优先使用根目录版本。修改网页时请同步两份。

## 2. 发布包内容

### 桌面端 `KeyDeck-v1.0.0.zip`

- `KeyDeck.exe`
- `KeyDeck.Headless.exe`
- `QRCoder.dll`
- `web\index.html`
- `assets\`（赞助图片）
- `docs\`（界面截图）
- `README.md`
- `LICENSE`
- `THIRD-PARTY-NOTICES.md`
- `licenses\`（第三方许可证正文）
- `KeyDeck-android.apk`

APK 也单独作为 Release 附件上传，方便手机直接下载；
放在 `KeyDeck.exe` 同目录时，桌面端“互联 → 安装 APK”可以直接分享。

### Android 发布附件

同一 Release 里再上传一份 `KeyDeck-android.apk`，方便手机浏览器直接下载。

## 3. 发布 Release

1. 在 KeyDeck 仓库 **Releases → Draft a new release**；
2. Tag 填 `v1.0.0`（带 `v`，程序会去掉前缀比较版本）；
3. 标题填 `KeyDeck 1.0.0`；
4. 说明正文写更新内容（程序“检测更新”会读取该正文）；
5. 上传 `KeyDeck-v1.0.0.zip` 和 `KeyDeck-android.apk`。

> 仓库必须公开，或至少 Release 可被匿名读取，否则“检测更新”会得到 404。

## 4. 签名与安装器

- 发布包默认未做代码签名，Windows SmartScreen 可能提示“未知发布者”；有代码签名证书后再给 exe/安装器签名。
- 如果使用 Inno Setup 制作安装包，仓库内提供了 `installer\KeyDeck.iss`，
  其中的 `VersionInfoCompany`、`VersionInfoVersion` 等元数据已写好，不要再用带 `X` 的占位值。
- 安装器同样需要签名才能避免 SmartScreen 警告。

## 5. 版本号

改版本时需要同时改：

- `windows/DeskLink.Win/Core/Protocol.cs` → `Version`
- `windows/DeskLink.Win/AssemblyInfo.cs` → `AssemblyVersion`
- `android/DeskLinkAndroid/app/src/main/java/com/desklink/app/Protocol.java` → `VERSION`
- `android/DeskLinkAndroid/app/build.gradle` → `versionName`
- `android/DeskLinkAndroid/build-apk.ps1` → `--version-name`
- `web/index.html` → hello 的 `appVersion`

## 6. 不要提交

- `*.keystore`（签名密钥，公开后别人可签你的升级包）
- `dist/`、`sdk/`、`sdk-download/`、`build-manual/`
- `%APPDATA%\DeskLink\` 下的 `devices.json`、`settings.json`、日志
