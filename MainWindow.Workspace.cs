using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace SSHDesk;

public sealed partial class MainWindow
{
    private const string Host = "sshdesk.local";
    private const string Origin = "https://" + Host;
    private const string PagePath = "/terminal.html";
    private const int ScrollbackLimit = 220_000;
    private static readonly string[] AssetPaths = ["/xterm.js","/xterm.css","/addon-fit.js"];
    private static readonly JsonSerializerOptions BrowserJson = new(JsonSerializerDefaults.Web);
    private CoreWebView2? webCore;
    private Task? bridgeInitialization;
    private byte[]? htmlAsset;
    private string workspaceToken = "", workspaceUri = "", bootId = "";
    private bool WorkspaceReady { get; set; }
    private bool transferBusy;

    private async Task OpenWorkspaceAsync(ServerState s)
    {
        if (shuttingDown || !states.ContainsKey(s.Profile.Id)) return;
        active = s;
        WorkspaceReady = false;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(WorkspaceCaption,"正在加载会话工作区");
        workspaceToken = Guid.NewGuid().ToString("N");
        workspaceUri = Origin + PagePath + "?w=" + workspaceToken;
        var currentToken = workspaceToken;
        Home.Visibility = Visibility.Collapsed;
        Workspace.Visibility = Visibility.Visible;
        WorkspaceCaption.Text = "正在加载工作区…";
        Notice.IsOpen = false;
        UpdateRow(s);
        try
        {
            await (bridgeInitialization ??= InitializeBridgeAsync());
            if (!SameWorkspace(s,currentToken) || webCore is null) return;
            if (bootId.Length != 0) webCore.RemoveScriptToExecuteOnDocumentCreated(bootId);
            var newBootId = await webCore.AddScriptToExecuteOnDocumentCreatedAsync(BootScript(s, currentToken));
            if (!SameWorkspace(s,currentToken)) {
                webCore.RemoveScriptToExecuteOnDocumentCreated(newBootId);
                return;
            }
            bootId = newBootId;
            webCore.Navigate(workspaceUri);
            if (!s.Profile.Paused && !s.Connecting && s.Session?.IsConnected != true)
                _ = ConnectAsync(s, true);
        }
        catch (Exception ex)
        {
            bridgeInitialization = null;
            ShowNotice("无法打开终端", "请确认系统已安装 Microsoft Edge WebView2 运行时，且应用目录下的资源齐全。" + SafeError(ex,s.Profile), InfoBarSeverity.Error);
            GoHome();
        }
    }

    private async Task InitializeBridgeAsync()
    {
        var assets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"Assets"));
        htmlAsset = File.ReadAllBytes(Path.Combine(assets,"terminal.html"));
        var data = Path.Combine(store.AppDataPath,"WebView2");
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null,data,null);
        await WorkspaceWeb.EnsureCoreWebView2Async(environment);
        if (shuttingDown) return;
        var core = WorkspaceWeb.CoreWebView2 ?? throw new InvalidOperationException("WebView2 尚未就绪。");
        webCore = core;
        var cfg = core.Settings;
        cfg.AreDevToolsEnabled = false;
        cfg.AreDefaultContextMenusEnabled = false;
        cfg.AreDefaultScriptDialogsEnabled = false;
        cfg.AreBrowserAcceleratorKeysEnabled = false;
        cfg.IsStatusBarEnabled = false;
        cfg.IsZoomControlEnabled = false;
        cfg.IsBuiltInErrorPageEnabled = false;
        cfg.IsPasswordAutosaveEnabled = false;
        cfg.IsGeneralAutofillEnabled = false;
        cfg.IsWebMessageEnabled = true;
        cfg.AreHostObjectsAllowed = false;
        core.SetVirtualHostNameToFolderMapping(Host,assets,CoreWebView2HostResourceAccessKind.Deny);
        core.NavigationStarting += (_, e) => {
            if (!IsCurrentPage(e.Uri)) e.Cancel = true;
            else WorkspaceReady = false;
        };
        core.FrameNavigationStarting += (_, e) => e.Cancel = true;
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, e) => FilterResource(core,e);
        core.WebMessageReceived += OnBridgeMessage;
        core.NavigationCompleted += (_, e) => {
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled && active is not null)
                ShowNotice("终端页面未加载", $"本地页面错误：{e.WebErrorStatus}", InfoBarSeverity.Error);
        };
        core.ProcessFailed += (_, _) => {
            if (shuttingDown || active is null) return;
            WorkspaceReady = false;
            ShowNotice("终端界面暂不可用","可返回服务器列表重新打开。SSH 会话没有被主动关闭。",InfoBarSeverity.Warning);
        };
    }

    private bool IsCurrentPage(string? url) =>
        active is not null && workspaceToken.Length != 0 && string.Equals(url,workspaceUri,StringComparison.Ordinal);

    private bool SameWorkspace(ServerState s, string token) =>
        !shuttingDown && ReferenceEquals(active,s) && workspaceToken == token;

    private void FilterResource(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var source = e.Request.Uri;
        if (IsCurrentPage(source) && htmlAsset is not null && e.Request.Method == "GET") {
            const string headers = "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n"
                + "X-Content-Type-Options: nosniff\r\n"
                + "Content-Security-Policy: default-src 'none'; script-src 'self' 'unsafe-inline'; "
                + "style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self' data:; "
                + "connect-src 'none'; object-src 'none'; frame-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'\r\n";
            e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(htmlAsset, writable:false).AsRandomAccessStream(),200,"OK",headers);
        } else if (!Uri.TryCreate(source,UriKind.Absolute,out var u) || u.Scheme != "https" || u.Host != Host ||
            !u.IsDefaultPort || u.UserInfo.Length > 0 || u.Query.Length > 0 || !AssetPaths.Contains(u.AbsolutePath,StringComparer.Ordinal) ||
            e.Request.Method != "GET")
            e.Response = core.Environment.CreateWebResourceResponse(null,403,"Forbidden","Content-Type: text/plain; charset=utf-8\r\n");
    }

    private string BootScript(ServerState s, string token)
    {
        var boot = JsonSerializer.Serialize(new { token, name=s.Profile.Name,target=s.Profile.Target,
            scope=s.Profile.Id.ToString(CultureInfo.InvariantCulture),tab=s.Profile.LastTab,
            theme=Root.ActualTheme == ElementTheme.Dark ? "dark" : "light" },BrowserJson);
        return $$"""
            (() => {
              'use strict';
              const boot={{boot}};
              if (window.top !== window || location.origin !== 'https://sshdesk.local' ||
                  location.pathname !== '/terminal.html' || location.search !== '?w='+boot.token) return;
              const bridge=window.chrome.webview;
              const post=(method,...args)=>bridge.postMessage({w:boot.token,method,args});
              const api={
                getServerName:()=>boot.name, getServerTarget:()=>boot.target,
                getWorkspaceLayoutScope:()=>boot.scope, getLastWorkspaceTab:()=>boot.tab,
                getThemeMode:()=>boot.theme, setThemeMode:(mode)=>post('theme',mode),
                sendInput:(data)=>post('input',data), resize:(cols,rows)=>post('resize',cols,rows),
                exec:(id,cmd)=>post('exec',id,cmd), copyText:(data)=>post('copy',data),
                reportWorkspaceBackState:(layered,tab)=>post('tab',!!layered,tab),
                sftpUpload:(dir)=>post('upload',dir), sftpDownload:(path)=>post('download',path),
                layoutHaptic:()=>{}
              };
              for (const method of ['sftpList','sftpRead','sftpMkdir','sftpDelete','sftpRename'])
                api[method]=(...args)=>post(method,...args);
              Object.defineProperty(window,'Android',{value:Object.freeze(api),enumerable:true});
              const inbound=new Set(['termWrite','termStatus','termExit','execResult','sftpResult','uploadDone','downloadDone','termFit']);
              bridge.addEventListener('message',e=>{
                const msg=e.data;
                if (msg?.w!==boot.token || !inbound.has(msg.method) || !Array.isArray(msg.a)) return;
                if (typeof window[msg.method]==='function') window[msg.method](...msg.a);
              });
              addEventListener('DOMContentLoaded',()=>post('ready'),{once:true});
            })();
            """;
    }

    private async void OnBridgeMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (active is not { } s || !IsCurrentPage(e.Source) || shuttingDown) return;
        var token = workspaceToken;
        try
        {
            var raw = e.WebMessageAsJson;
            if (raw.Length > 800_000) return;
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 6 });
            var msg = doc.RootElement;
            if (msg.ValueKind != JsonValueKind.Object || !msg.TryGetProperty("w",out var w) || w.ValueKind != JsonValueKind.String || w.GetString() != token ||
                !msg.TryGetProperty("method",out var methodValue) || methodValue.ValueKind != JsonValueKind.String ||
                !msg.TryGetProperty("args",out var a) || a.ValueKind != JsonValueKind.Array || a.GetArrayLength() > 4) return;
            var method = methodValue.GetString();
            if (method == "ready")
            {
                if (WorkspaceReady) return;
                WorkspaceReady = true;
                WorkspaceCaption.Text = "工作区";
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(WorkspaceCaption,"会话工作区已加载");
                FlushOutput(s, replay:true);
                PostStatus(s);
                if (s.Session?.IsConnected == true) await StartShellAsync(s);
                return;
            }
            if (!WorkspaceReady) return;
            switch (method)
            {
                case "theme":
                    if (Str(a,0,8) is "dark" or "light") {
                        var before = profiles.Theme; profiles.Theme = Str(a,0,8)!;
                        if (SaveProfiles()) ApplyTheme(); else profiles.Theme = before;
                    }
                    break;
                case "tab":
                    if (Str(a,1,8) is "monitor" or "terminal") {
                        var tab = Str(a,1,8)!;
                        if (tab != s.Profile.LastTab) { s.Profile.LastTab = tab; SaveProfiles(); }
                    }
                    break;
                case "resize":
                    if (a.GetArrayLength() == 2 && a[0].TryGetInt32(out var cols) && a[1].TryGetInt32(out var rows) && s.Session is { } resizing)
                        await resizing.ResizeAsync(Math.Clamp(cols,2,1000),Math.Clamp(rows,2,500));
                    break;
                case "input":
                    if (Str(a,0,32768) is { Length: > 0 } text) await SendInputAsync(s, token, text);
                    break;
                case "copy":
                    if (Str(a,0,263000) is { } clipboard && clipboard.Length > 0)
                    {
                        var data = new DataPackage();
                        data.SetText(clipboard);
                        Clipboard.SetContent(data);
                    }
                    break;
                case "exec":
                    if (RequestId(a,0,'r') is { } id && Str(a,1,65536) is { Length: > 0 } command)
                        await RunExecAsync(s,token,id,command);
                    break;
                case "sftpList":
                case "sftpRead":
                case "sftpMkdir":
                case "sftpDelete":
                case "sftpRename":
                    if (RequestId(a,0,'f') is { } fileId && Str(a,1,8192) is { } first) {
                        var second = method == "sftpRename" ? Str(a,2,8192) : null;
                        if (method != "sftpRename" || second is not null)
                            await RunSftpAsync(s,token,fileId,method,second is null ? [first] : [first,second]);
                    }
                    break;
                case "upload":
                case "download":
                    if (Str(a,0,8192) is { } file && file.IndexOf('\0') < 0) await TransferAsync(s,token,method,file);
                    break;
            }
        }
        catch (Exception ex)
        {
            if (SameWorkspace(s,token)) ShowNotice("操作未完成",SafeError(ex,s.Profile),InfoBarSeverity.Warning);
        }
    }

    private static string? Str(JsonElement args, int idx, int limit)
    {
        if (idx >= args.GetArrayLength() || args[idx].ValueKind != JsonValueKind.String) return null;
        var v = args[idx].GetString();
        return v?.Length <= limit ? v : null;
    }
    private static string? RequestId(JsonElement args, int idx, char prefix)
    {
        var id = Str(args,idx,18);
        return id is { Length: > 1 } && id[0] == prefix && id.Skip(1).All(c => c is >= '0' and <= '9') ? id : null;
    }

    private void Post(ServerState s, string method, params object?[] a)
    {
        if (!WorkspaceReady || !ReferenceEquals(active,s) || shuttingDown || webCore is not { } core ||
            !IsCurrentPage(core.Source)) return;
        try { core.PostWebMessageAsJson(JsonSerializer.Serialize(new {w=workspaceToken,method,a},BrowserJson)); }
        catch (InvalidOperationException) { }
        catch (System.Runtime.InteropServices.COMException) { }
    }
    private void PostStatus(ServerState s)
    {
        if (s.Status == "已连接" && s.Session?.IsConnected == true) Post(s,"termStatus","已连接");
        else if (s.Connecting && !s.TrustBlocked) Post(s,"termStatus",s.Status == "核对指纹" ? "正在认证：核对指纹" : "正在连接…");
        else Post(s,"termExit",s.Profile.Paused ? "已手动暂停" : s.Details);
    }

    private async Task StartShellAsync(ServerState s)
    {
        var t = s.Session;
        if (t?.IsConnected != true) return;
        try { await t.EnsureShellAsync(); }
        catch (Exception ex) {
            if (ReferenceEquals(t,s.Session)) Post(s,"termWrite","\r\n[终端未打开：" + SafeError(ex,s.Profile) + "]\r\n");
        }
    }

    private async Task SendInputAsync(ServerState s,string token,string text)
    {
        var t = s.Session;
        if (t?.IsConnected != true)
        {
            if (!s.Connecting) Post(s,"termExit","未连接。点击上方「连接」重试");
            return;
        }
        await s.InputGate.WaitAsync();
        try
        {
            if (!SameWorkspace(s,token) || !ReferenceEquals(t,s.Session) || !t.IsConnected) return;
            await t.SendAsync(text);
        }
        catch (Exception ex) {
            if (SameWorkspace(s,token)) Post(s,"termWrite","\r\n[发送失败：" + SafeError(ex,s.Profile) + "]\r\n");
        }
        finally { s.InputGate.Release(); }
    }

    private async Task RunExecAsync(ServerState s,string token,string id,string command)
    {
        var t = s.Session;
        string result;
        try { result = t?.IsConnected == true ? await t.ExecAsync(command) : "尚未连接"; }
        catch (Exception ex) { result = "执行失败：" + SafeError(ex,s.Profile); }
        if (SameWorkspace(s,token)) Post(s,"execResult",id,result);
    }

    private async Task RunSftpAsync(ServerState s,string token,string id,string method,string[] args)
    {
        var t = s.Session;
        object result;
        try
        {
            if (t?.IsConnected != true) result = new {ok=false,error="当前未连接"};
            else result = await t.SftpAsync(method,args);
        }
        catch (Exception ex) { result = new {ok=false,error=SafeError(ex,s.Profile)}; }
        if (SameWorkspace(s,token)) Post(s,"sftpResult",id,JsonSerializer.Serialize(result,BrowserJson));
    }

    private async Task TransferAsync(ServerState s,string token,string method,string remote)
    {
        var t = s.Session;
        var upload = method == "upload";
        var callback = upload ? "uploadDone" : "downloadDone";
        if (transferBusy) { Post(s,callback,false,"已有正在进行的文件选择或传输"); return; }
        if (t?.IsConnected != true) { Post(s,callback,false,"当前未连接"); return; }
        transferBusy = true;
        try
        {
            if (upload)
            {
                var pick = new FileOpenPicker();
                InitializeWithWindow.Initialize(pick,WindowNative.GetWindowHandle(this));
                pick.FileTypeFilter.Add("*");
                var file = await pick.PickSingleFileAsync();
                if (file is null || !SameWorkspace(s,token) || !ReferenceEquals(t,s.Session)) return;
                await using var input = await file.OpenStreamForReadAsync();
                await t.UploadAsync(input,remote,file.Name);
            }
            else
            {
                var pick = new FileSavePicker();
                InitializeWithWindow.Initialize(pick,WindowNative.GetWindowHandle(this));
                var remoteName = Path.GetFileName(remote.Replace('/','\\'));
                if (string.IsNullOrWhiteSpace(remoteName)) remoteName = "下载文件";
                foreach (char bad in Path.GetInvalidFileNameChars()) remoteName = remoteName.Replace(bad,'_');
                var extension = Path.GetExtension(remoteName);
                if (extension.Length > 15 || extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c))) extension = "";
                pick.FileTypeChoices.Add("文件",[extension.Length > 0 ? extension : ".bin"]);
                pick.SuggestedFileName = extension.Length > 0 ? Path.GetFileNameWithoutExtension(remoteName) : remoteName;
                var file = await pick.PickSaveFileAsync();
                if (file is null || !SameWorkspace(s,token) || !ReferenceEquals(t,s.Session)) return;
                var tempPath = Path.Combine(store.AppDataPath, $"transfer-{Guid.NewGuid():N}.tmp");
                await using var buffer = new FileStream(tempPath,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,64*1024,FileOptions.Asynchronous|FileOptions.DeleteOnClose);
                await t.DownloadAsync(remote,buffer);
                buffer.Position = 0;
                await using var output = await file.OpenStreamForWriteAsync();
                output.SetLength(0);
                await buffer.CopyToAsync(output);
                await output.FlushAsync();
            }
            if (SameWorkspace(s,token)) Post(s,callback,true,"");
        }
        catch (Exception ex) { if (SameWorkspace(s,token)) Post(s,callback,false,SafeError(ex,s.Profile)); }
        finally { transferBusy = false; }
    }

    private void CaptureOutput(ServerState s,SshSession transport,string text)
    {
        if (!ReferenceEquals(s.Session,transport) || shuttingDown) return;
        lock (s.OutputSync)
        {
            if (!ReferenceEquals(s.Session,transport)) return;
            s.Pending.Append(text);
            Limit(s.Pending);
            if (s.FlushScheduled) return;
            s.FlushScheduled = true;
        }
        if (!DispatcherQueue.TryEnqueue(() => FlushOutput(s)))
            lock (s.OutputSync) s.FlushScheduled = false;
    }
    private static void Limit(System.Text.StringBuilder b)
    {
        var extra = b.Length - ScrollbackLimit;
        if (extra > 0) b.Remove(0,extra + (char.IsLowSurrogate(b[extra]) ? 1 : 0));
    }
    private void FlushOutput(ServerState s, bool replay = false)
    {
        string text;
        lock (s.OutputSync)
        {
            var length = s.Pending.Length;
            if (length > 0 && char.IsHighSurrogate(s.Pending[length-1])) length--;
            text = s.Pending.ToString(0,length);
            s.Pending.Remove(0,length);
            s.History.Append(text); Limit(s.History);
            if (replay) text = s.History.ToString();
            s.FlushScheduled = false;
        }
        if (text.Length > 0) Post(s,"termWrite",text);
    }
    private static void ClearScrollback(ServerState s)
    {
        lock (s.OutputSync) { s.Pending.Clear(); s.History.Clear(); }
    }

    private async void OnBack(object sender,RoutedEventArgs e)
    {
        var s = active;
        var token = workspaceToken;
        if (s is null) return;
        if (WorkspaceReady && webCore is { } core)
        {
            try { if (await core.ExecuteScriptAsync("typeof window.handleAndroidBack === 'function' && window.handleAndroidBack()") == "true") return; }
            catch { }
        }
        if (SameWorkspace(s,token)) GoHome();
    }
    private void GoHome()
    {
        if (active is { } s) Post(s,"termExit","返回服务器列表");
        WorkspaceReady = false;
        active = null;
        workspaceToken = "";
        workspaceUri = "";
        Workspace.Visibility = Visibility.Collapsed;
        Home.Visibility = Visibility.Visible;
        UpdateHomeStatus();
        Tick();
    }
    private async void OnWorkspaceConnection(object sender,RoutedEventArgs e)
    {
        if (active is { } s) await ToggleConnectionAsync(s);
    }
}
