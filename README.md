# 轻和浏览器 Qinghe Browser

一个用 C# / .NET 8 / WinForms 写的 Windows 桌面浏览器，网页渲染内核是 Microsoft Edge WebView2（Chromium）。
界面外壳（标签栏、地址栏、书签栏、下载浮窗、菜单）全部用 GDI+ 自绘，不依赖任何第三方 UI 控件库。

- **版本**：5.0.0（2026.12）
- **开发者**：xiaochen
- **内核**：Microsoft Edge WebView2（Chromium）

## 特性

- **多标签浏览**：统一标签宽度、标签拖拽排序、标签固定、重新打开已关闭标签
- **地址栏**：胶囊形设计、搜索建议、收藏星标内嵌在胶囊内部
- **内置页面**：主页、设置、历史记录、收藏夹、下载、关于（全部内置，无外部请求）
- **收藏夹**：支持文件夹层级、HTML 导入导出（Netscape 书签格式）
- **下载**：MD3 浮窗 + 独立下载页，支持暂停后取消、打开所在文件夹
- **历史记录**：按日期分组、访问计数、单条删除、按时间范围清除
- **无痕模式**、**页内查找**、**全屏**、**开发者工具**、**缩放**
- **内存管理**：后台标签自动挂起 / 丢弃，音频播放与下载中的标签不会被休眠
- **外观**：Material Design 3 配色，支持浅色 / 深色 / 跟随系统，标签栏可单独染色
- **界面语言**：简体中文 / English

## 设计规范

界面遵循 Material Design 3 的 colour roles、state layers、shape scale 与 elevation，
并适配到 Windows 桌面端：

- **4px 栅格**：所有组件的内边距、外边距、图标尺寸、圆角都是 4 的整数倍，经 `Ui.Px()` 按 DPI 缩放后再吸附栅格
- **标签栏**：高 40px，标签高 32px，标签间距 4px，圆角 8px
- **工具栏**：高 48px，图标统一 20×20，按钮点击区域 36×36，地址栏圆角 24px、左右内边距 12px
- **书签栏**：高 32px
- **配色**：从蓝色源色生成 MD3 色阶（不使用 M3 baseline 紫），标签栏是唯一可染色区域
- **排版**：外壳字体微软雅黑，文字全部垂直居中

## 运行要求

- Windows 10 / 11
- [Microsoft Edge WebView2 运行时](https://go.microsoft.com/fwlink/p/?LinkId=2124703)
- [.NET 8 桌面运行时](https://dotnet.microsoft.com/download/dotnet/8.0)

## 构建

```bash
# 还原依赖并编译
dotnet build -c Release

# 发布为可直接分发的目录
dotnet publish -c Release -r win-x64 --self-contained false
```

产物位于 `bin/Release/net8.0-windows/win-x64/publish/`，双击 `QingheBrowser.exe` 即可运行。

## 目录结构

```
├── Program.cs                  入口：命令行参数、单实例、异常兜底
├── Browser/
│   ├── TabHost.cs              标签页生命周期、导航、下载、内存管理
│   └── InternalPages.cs        内置页路由、虚拟主机映射、WebView2 环境
├── Core/
│   ├── Models.cs               AppSettings / BookmarkItem / HistoryEntry / DownloadRecord
│   ├── SettingsStore.cs        设置读写（锁内序列化，避免并发丢写）
│   ├── HistoryStore.cs         历史记录（追加式落盘，避免全量重写）
│   ├── BookmarkStore.cs        收藏夹（含 Netscape HTML 导入导出）
│   ├── Downloads.cs            下载记录（进度更新节流落盘）
│   ├── JsonStore.cs            带备份的 JSON 读写
│   ├── AppPaths.cs             数据目录解析（支持便携模式）
│   ├── Diagnostics.cs          日志
│   └── UrlHelper.cs            URL 规范化与内置页识别
├── Shell/                      外壳 UI（全部 GDI+ 自绘）
│   ├── Theme.cs                MD3 色板、字体缓存、ChromeDraw 绘图工具
│   ├── Icons.cs                统一 24 单位网格、2.0 描边的矢量图标
│   ├── Ui.cs                   4px 栅格与 DPI 缩放
│   ├── TitleBar.cs             标题栏与窗口按钮
│   ├── TabStrip.cs             标签栏
│   ├── ToolBar.cs              导航工具栏与 IconButton
│   ├── AddressRow.cs           地址栏胶囊与搜索建议
│   ├── ChromePanel.cs          外壳布局
│   ├── Bars.cs                 查找栏、书签栏
│   ├── DownloadFlyout.cs       下载浮窗
│   ├── ExplorerBar.cs          收藏夹 / 历史侧栏
│   ├── Md3MenuRenderer.cs      MD3 菜单渲染器
│   ├── NativeSurface.cs        WebView2 合成表面同步
│   ├── Snackbar.cs             提示条
│   ├── MainForm.cs             主窗口
│   ├── MainForm.Bridge.cs      内置页 ↔ 外壳桥接（含来源校验与设置白名单）
│   └── MainForm.Commands.cs    快捷键与右键菜单
├── web/                        内置页面（Chromium 渲染）
│   ├── home.html / settings.html / history.html
│   ├── bookmarks.html / downloads.html / about.html
│   ├── welcome.html / error.html
│   ├── css/app.css             MD3 设计令牌与组件样式
│   └── js/bridge.js            桥接封装、国际化、主题同步
└── selfcheck.py                交付前自查脚本（契约 / 4px 栅格 / 死设置残留）
```

## 快捷键

| 快捷键 | 功能 |
| --- | --- |
| `Ctrl+T` / `Ctrl+W` | 新建 / 关闭标签页 |
| `Ctrl+Shift+T` | 重新打开关闭的标签页 |
| `Ctrl+Tab` | 切换标签页 |
| `Ctrl+1..8` / `Ctrl+9` | 跳到第 N 个 / 最后一个标签页 |
| `Ctrl+L` / `Alt+D` / `F6` | 选中地址栏 |
| `Ctrl+F` | 页内查找 |
| `Ctrl+D` | 收藏当前页 |
| `Ctrl+H` / `Ctrl+J` | 历史记录 / 下载 |
| `Ctrl+I` | 收藏夹侧栏 |
| `F5` / `Ctrl+F5` | 刷新 / 强制刷新 |
| `Ctrl+加号` / `减号` / `0` | 放大 / 缩小 / 重置 |
| `F11` | 全屏 |
| `F12` | 开发者工具 |
| `Ctrl+Shift+N` | 无痕窗口 |
| `Ctrl+Alt+R` | 重置渲染表面（画面残留时使用） |

## 命令行参数

```
QingheBrowser.exe [网址...]      打开一个或多个网址
QingheBrowser.exe --inprivate    无痕窗口
QingheBrowser.exe --sw-compose   本次运行改用软件合成（不写入设置）
```

## 数据位置

- 默认：`%LOCALAPPDATA%\QingheBrowser\`
- 便携：在 exe 旁放一个空的 `portable.txt`，数据就存到 `UserData\`

## 安全说明

内置页通过虚拟主机 `https://qinghe.local/` 提供，桥接消息只接受来自该来源的请求；
设置写入有 key 白名单与类型 / 范围校验；`打开文件夹` 类操作只允许数据目录与下载目录，
拒绝 UNC 路径与可执行文件后缀。
