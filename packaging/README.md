# Windows EXE 安装包

使用 Inno Setup 6 编译 x64 安装程序。默认按当前 Windows 用户安装到
`%LOCALAPPDATA%\Programs\GitHubStore`，无需管理员权限，可在向导中更改目录。

安装包包含 .NET 8 和 Windows App SDK 运行库，不要求目标电脑安装 .NET SDK。
开始菜单会创建 GitHubStore 入口，桌面快捷方式为可选项；Windows“已安装的应用”中提供卸载入口。
卸载只删除客户端安装文件与快捷方式，保留 `%LOCALAPPDATA%\GitHubStore` 中的用户数据（`githubstore.db`、旧版迁移备份等）、
下载缓存和用户通过客户端安装的软件。启动器手动入口、启动次数及历史自定义数据同属用户数据，卸载客户端不会清空；移除启动器入口与卸载客户端/第三方软件是不同操作。

## 当前产物状态（2026-12-16）

最新本地安装包为 **v0.1.41**：[GitHubStore-Setup-0.1.41-win-x64.exe](../dist/GitHubStore-Setup-0.1.41-win-x64.exe)，附 [SHA-256 校验文件](../dist/GitHubStore-Setup-0.1.41-win-x64.exe.sha256)。在 v0.1.40 基础上增强已安装页与启动器卸载：无 Windows 登记时查找唯一的安装器自带卸载程序，启动器条目右键新增“卸载”。大小 **51,839,169 字节**，文件版本 `0.1.41.0`，SHA-256 为 `64898b0a959792f7dd83f30f29ceaa66987055b2bb2334daf6f1efb66738c7ba`。构建元数据见 [installer-build.json](../dist/installer-build.json)。

Debug x64 全解决方案（6 个项目）构建 0 警告、0 错误，同进程完整回归 **1,947 项测试通过、0 失败、0 跳过**，报告 [inprocess-tests-Debug-x64.json](../artifacts/test-results/inprocess-tests-Debug-x64.json)。Windows x64 自包含发布与 Inno Setup 编译成功，安装包版本与摘要已核验。本次没有替换已安装客户端，也未执行新包的安装卸载全流程。

### 历史 v0.1.40 产物（2026-12-15）

**v0.1.40**：[GitHubStore-Setup-0.1.40-win-x64.exe](../dist/GitHubStore-Setup-0.1.40-win-x64.exe)，附 [SHA-256 校验文件](../dist/GitHubStore-Setup-0.1.40-win-x64.exe.sha256)。在 v0.1.39 的 Mica 标题栏延伸基础上，修复手动添加仓库时 `source` 前缀普通资产被误判为源码包导致预览无可用下载包的问题（SourceWeft 等）。大小 **51,859,046 字节**，文件版本 `0.1.40.0`，SHA-256 为 `c528644159f81653f24442fdbc23c53f8fa30995f452690dd9ab5541177b7f21`。构建元数据见 [installer-build.json](../dist/installer-build.json)。

Debug x64 全解决方案（6 个项目）构建 0 警告、0 错误，同进程完整回归 **1,943 项测试通过、0 失败、0 跳过**，报告 [inprocess-tests-Debug-x64.json](../artifacts/test-results/inprocess-tests-Debug-x64.json)。Windows x64 自包含发布与 Inno Setup 编译成功，安装包版本与摘要已核验。本次没有替换已安装客户端，也未执行新包的安装卸载全流程。

### 历史 v0.1.39 产物（2026-12-15）

**v0.1.39**：[GitHubStore-Setup-0.1.39-win-x64.exe](../dist/GitHubStore-Setup-0.1.39-win-x64.exe)，附 [SHA-256 校验文件](../dist/GitHubStore-Setup-0.1.39-win-x64.exe.sha256)。将 Mica 标题栏无缝延伸至左侧导航栏。大小 **51,859,259 字节**，文件版本 `0.1.39.0`，SHA-256 为 `db594b97c0f48c46b1b19efdbe9f15ab05e6532cb2e362d64bf7293b40ae1f54`。构建元数据见 [installer-build.json](../dist/installer-build.json)。

### 历史 v0.1.38 产物（2026-12-15）

**v0.1.38**：[GitHubStore-Setup-0.1.38-win-x64.exe](../dist/GitHubStore-Setup-0.1.38-win-x64.exe)，附 [SHA-256 校验文件](../dist/GitHubStore-Setup-0.1.38-win-x64.exe.sha256)。在 v0.1.37 基础上回退导航菜单栏主题色覆盖并恢复默认配色，将窗口标题栏底色与左侧菜单栏统一（深色 `#202020`、浅色 `#F3F3F3`）。大小 **51,853,777 字节**，文件版本 `0.1.38.0`，SHA-256 为 `a5c6d4b7d072e1f034f97e9f5949d835e773e9ab8a2abd6d6038665a2d9e076c`。构建元数据见 [installer-build.json](../dist/installer-build.json)。

Debug x64 全解决方案（6 个项目）构建 0 警告、0 错误，同进程完整回归 **1,940 项测试通过、0 失败、0 跳过**，报告 [inprocess-tests-Debug-x64.json](../artifacts/test-results/inprocess-tests-Debug-x64.json)。Windows x64 自包含发布与 Inno Setup 编译成功，安装包版本与摘要已核验。本次没有替换已安装客户端，也未执行新包的安装卸载全流程。

### 历史 v0.1.37 产物（2026-12-15）

**v0.1.37**：[GitHubStore-Setup-0.1.37-win-x64.exe](../dist/GitHubStore-Setup-0.1.37-win-x64.exe)，附 [SHA-256 校验文件](../dist/GitHubStore-Setup-0.1.37-win-x64.exe.sha256)。在 v0.1.34 基础上完成 SQLite 统一存储与内置种子库、精简设置菜单、移除远端 `catalog.json` 同步、导航菜单栏主题色，并将客户端手动添加的 19 个仓库并入软件库（143 条）。大小 **51,868,400 字节**，文件版本 `0.1.37.0`，SHA-256 为 `b916e224dca0236b06e098bfb238e686f00fc8284be4285fe206d7dc60959cb5`。构建元数据见 [installer-build.json](../dist/installer-build.json)。

### 历史 v0.1.34 产物（2026-12-09）

**v0.1.34**：[GitHubStore-Setup-0.1.34-win-x64.exe](../dist/GitHubStore-Setup-0.1.34-win-x64.exe)，附 [SHA-256 校验文件](../dist/GitHubStore-Setup-0.1.34-win-x64.exe.sha256)。修复安装器（EXE/MSI）应用内升级被“目标目录/应用登记已存在”拦截：升级允许覆盖已有安装并沿用原安装登记，按 `executableRelativePath` 记录正确主程序；保留中文软件介绍、GitHub 访问令牌、命令行工具 PowerShell 启动、启动器失效条目移除、软件库 123 条与 Electron `win32-x64` 选包修复。大小 **50,645,671 字节**，文件版本 `0.1.34.0`，SHA-256 为 `173991c4a06274679837c825cf945e582a87d423631bab709540bdc62138c5b1`。构建元数据见 [installer-build.json](../dist/installer-build.json)。

Release x64 应用与测试项目构建 0 警告、0 错误，完整回归 **1,962 项测试通过、0 失败、0 跳过**，报告 [inprocess-Release-x64.json](../artifacts/test-results/inprocess-Release-x64.json)。自包含发布及 Inno Setup 编译成功，安装包版本与摘要已核验。本次没有替换已安装客户端，也未执行新包的安装卸载全流程。

### 历史 v0.1.33 产物

**v0.1.33**：[GitHubStore-Setup-0.1.33-win-x64.exe](../dist/GitHubStore-Setup-0.1.33-win-x64.exe)，修复安装器升级传策略并显示状态；大小 **50,638,349 字节**，文件版本 `0.1.33.0`，SHA-256 为 `1ec707278f2e520854dd6405e96a1844ed30bce52ef17ebff2068570336ae8e2`。

### 历史 v0.1.32 产物

**v0.1.32**：[GitHubStore-Setup-0.1.32-win-x64.exe](../dist/GitHubStore-Setup-0.1.32-win-x64.exe)，新增中文软件介绍与安装器应用内升级；大小 **50,629,073 字节**，文件版本 `0.1.32.0`，SHA-256 为 `270969f60ddaee63c81ed6ba6bab4d8c3b81f402e43cd965a8453d71adf22c13`。

### 历史 v0.1.31 产物

**v0.1.31**：[GitHubStore-Setup-0.1.31-win-x64.exe](../dist/GitHubStore-Setup-0.1.31-win-x64.exe)，新增 GitHub 访问令牌、元数据条件缓存与限流提示；大小 **50,624,626 字节**，文件版本 `0.1.31.0`，SHA-256 为 `acfb97fe98dc271a55ebf299c231d2a766882cd0680a8fb3d86d7325fb294b32`。

### 历史 v0.1.30 产物

**v0.1.30**：[GitHubStore-Setup-0.1.30-win-x64.exe](../dist/GitHubStore-Setup-0.1.30-win-x64.exe)，新增启动器对“程序文件不存在或已被移动”的条目提供“从启动器移除”；大小 **50,680,586 字节**，文件版本 `0.1.30.0`，SHA-256 为 `9edcb6e29ebf50c7d3c13782aefb1606717a4e4b2156d918f9114d6ed330fea6`。

### 历史 v0.1.29 产物

**v0.1.29**：[GitHubStore-Setup-0.1.29-win-x64.exe](../dist/GitHubStore-Setup-0.1.29-win-x64.exe)，包含命令行工具在 PowerShell 中启动、软件库 96 条与 Electron `win32-x64` 选包修复；大小 **50,661,242 字节**，文件版本 `0.1.29.0`，SHA-256 为 `117cc4045a3317a019a0d47b5687ab18e3fd093e0a8bfb05eca3757aff67b7c0`。

### 历史 v0.1.23 产物

**v0.1.23**：[GitHubStore-Setup-0.1.23-win-x64.exe](../dist/GitHubStore-Setup-0.1.23-win-x64.exe)，包含 EXE/MSI 优先使用配置目录及外部实际目录核对登记修复；大小 **50,639,171 字节**，文件版本 `0.1.23.0`，SHA-256 为 `c4ebe314874a96171b1e04ca9dc86391723d8a916e5a1ce7aa3cebf08ad6d95f`。

### 历史 v0.1.22 产物

本次交付版本为 **v0.1.22**，已生成 [GitHubStore-Setup-0.1.22-win-x64.exe](../dist/GitHubStore-Setup-0.1.22-win-x64.exe) 与 [SHA-256 文件](../dist/GitHubStore-Setup-0.1.22-win-x64.exe.sha256)，包含当前 128×128 方卡、只编辑路径/参数、快捷方式解析及路径/参数原子保存。安装包为 **50,656,049 字节**，文件版本 `0.1.22.0`，SHA-256 为 `571c97b79340d9cbf00105631c1c61c62ead4c1c15ff8081c303203214d05a9f`；构建元数据见 [installer-build.json](../dist/installer-build.json)。

Release x64 测试项目构建 0 警告、0 错误，完整回归 **1908 通过、0 失败、0 跳过**，报告 [release-0.1.22-Release-x64.json](../artifacts/test-results/release-0.1.22-Release-x64.json)；自包含 `dotnet publish` 与 Inno Setup 编译成功。发布输出使用隔离数据目录启动，PID `18876`，窗口标题“GitHubStore · 开源应用目录”，句柄 `395604`，`Responding=true`，请求正常关闭后退出码 0，报告 [release-0.1.22-smoke.json](../artifacts/test-results/release-0.1.22-smoke.json)。该结果不代替安装器安装/卸载全流程或最新属性界面点击验收；本节也不提前宣称远端 CI 或正式 Release 已成功。

历史本地 0.1.21 包包含早期手动添加、计数排序与完整属性编辑，不包含后续方卡及精简属性/解析改动；其 2026-11-01 产物为 50,631,969 字节，文件版本 `0.1.21.0`，SHA-256 为 `25e716577d6497949e92c8d8f5524b88001a0c7617a320dee9d635b7497b89ad`，对应当时 1894 项测试。更多版本区别见 [近期更新](../docs/CHANGELOG.md#当前产物与验证边界)，详细证据范围见 [开发与验证](../DEVELOPMENT.md)。

## 重新打包

先安装从 [Inno Setup 官网](https://jrsoftware.org/isdl.php) 下载的编译器，再在项目根目录运行：

```powershell
.\scripts\build-installer.ps1 -Version 0.1.41 -CompilerPath 'C:\Path\To\ISCC.exe'
```

上述命令展示本次 v0.1.41 产物的打包方式，该版本现已生成；再次打包应按实际发布计划设置新版本号，避免覆盖已有产物。脚本执行 Release 自包含发布，每次使用独立暂存目录，然后生成：

- `dist\GitHubStore-Setup-0.1.41-win-x64.exe`
- 对应的 `.exe.sha256` 校验文件
- `dist\installer-build.json` 构建元数据

为避免覆盖已交付文件，同一版本的安装包已存在时脚本会停止；新发布应使用新版本号。
打包定义见 [GitHubStore.iss](GitHubStore.iss)，构建脚本见 [build-installer.ps1](../scripts/build-installer.ps1)。
当前未配置代码签名证书，因此生成的 GitHubStore 安装包未签名。

### 内置种子数据库

打包脚本会用 `tools/GitHubStore.SeedDb` 从 [CuratedCatalog.seed.json](../src/GitHubStore.Core/Catalog/CuratedCatalog.seed.json) 生成一份含软件目录的 `githubstore.db`，放进发布目录的 `seed\githubstore.db`，并随 `[Files]` 一起装到 `{app}\seed`。程序首次启动时，如果 `%LOCALAPPDATA%\GitHubStore\githubstore.db` 尚不存在且无旧版 JSON 数据，会把这份种子数据库复制过去，新装用户离线即可看到完整目录。已有的用户数据库（含旧版升级迁移场景）不会被覆盖；采用失败也不会阻止启动，程序会按正常流程自行创建数据库并回退到内嵌种子资源。
