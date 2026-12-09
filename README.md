# SSH 客户端 · Windows
Windows x64 桌面版，基于 WinUI 3 与 Windows App SDK，参照 Android V1.1.1。服务器列表为 WinUI 3 原生界面，会话工作区复用同一套 xterm.js、监控、布局和快捷命令界面，用本地 WebView2 呈现。

Windows 界面修订：主页、监控和终端采用统一的深浅配色与单色线性图标；保留安卓版的主要操作入口。窄窗口保留监控和命令面板自适应。

## 安装与卸载
在 [Releases](https://github.com/ggyyuig/windows-ssh-app/releases/latest) 下载 Windows x64 安装程序。双击 `SSHDesk-V1.1.1-Windows-x64-Setup.exe`，点击「安装」。无需管理员权限。安装目录为 `%LOCALAPPDATA%\Programs\SSHDesk`，可从桌面或开始菜单打开。卸载：Windows 设置 → 应用 → 已安装的应用 → SSHDesk。卸载保留服务器配置。安装要求 Microsoft Edge WebView2 Runtime。

## 便携版
解压完整的 x64 便携包，运行 SSHDesk.exe。不要只把 EXE 移出目录。本包不需要安装或信任应用证书，但电脑须有 Microsoft Edge WebView2 Runtime。
首次添加或连接服务器时，请在可信渠道核对公钥指纹。密码、私钥及配置由当前 Windows 用户的 DPAPI 加密；Android 的已保存服务器和历史配置不会导入。
首页点击「刷新」更新所有服务器。关闭应用后停止连接；单独手动断开则不重连，直到主动连接或恢复自动连接。

## 功能
- 服务器新增、编辑和删除；密码/私钥认证、已信任服务器自动连接、连接保活与断线重试。
- 首页 CPU、内存和网络；工作区实时 CPU、内存、磁盘、负载、上下行及系统磁贴；磁贴排序/编辑、命令中心和结果页。
- 内嵌与完整终端、按键条、收藏命令、快捷键、终端字号预览、会话布局恢复及主题设置。
- SFTP 目录浏览、文本预览、上传、下载、重命名、删除及新建文件夹；上传不会自动覆盖同名文件。
- Android 下拉刷新改为 Windows 顶栏刷新，系统手势改为 Windows 返回按钮、键盘与桌面窗口交互。监控命令以 Linux 服务器为目标。

## 用源码构建
需要 Windows、x64 .NET SDK 8 和 NuGet 访问。从项目根运行：
    powershell -ExecutionPolicy Bypass -File .\build.ps1
源码不包含任何真实服务器配置或凭据。构建输出在 out\win-x64。附带本机测试：
    powershell -ExecutionPolicy Bypass -File .\tests\run.ps1
测试需要 Python + Paramiko，临时监听 127.0.0.1、使用测试账号和临时文件；不会接触真实服务器。

## 第三方
- xterm.js 与 addon-fit：MIT；许可见 Assets\XTERM_LICENSE.txt。
- Microsoft Windows App SDK、WebView2 与 .NET：各组件以其原始 NuGet 和运行时许可为准。
- SSH.NET：MIT。无特意移除上游版权或许可文本。