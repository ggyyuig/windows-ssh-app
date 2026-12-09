using Renci.SshNet;
using System.Security.Cryptography;
using System.Text;

namespace SSHDesk;

public sealed class SshSession : IDisposable
{
    private readonly string _host, _user, _password, _privateKey, _passphrase;
    private readonly int _port;
    private readonly Func<string, Task<bool>> _verify;
    private readonly SemaphoreSlim _gate = new(1);
    private readonly SemaphoreSlim _transferBound = new(2);
    private SshClient? _ssh;
    private ShellStream? _shell;
    private int _cols=100, _rows=30;
    private volatile bool _disposed;
    private int _failures;
    private DateTime _retryAfter;
    private string _lastError="";
    private volatile string? _approvedKey;
    public event Action<string>? Status, Output;
    public bool IsConnected => !_disposed && _ssh?.IsConnected == true;
    public SshSession(string host, int port, string user, string password, string privateKey, string passphrase, Func<string,Task<bool>> verifyKey)
    {
        _host=host; _port=port; _user=user; _password=password??""; _privateKey=privateKey??""; _passphrase=passphrase??""; _verify=verifyKey;
    }
    private (ConnectionInfo info, PrivateKeyFile? key) Auth()
    {
        PrivateKeyFile? key=null;
        try {
            AuthenticationMethod method;
            if (_privateKey.Length != 0) {
                using var data = new MemoryStream(Encoding.UTF8.GetBytes(_privateKey));
                key = _passphrase.Length > 0 ? new PrivateKeyFile(data, _passphrase) : new PrivateKeyFile(data);
                method = new PrivateKeyAuthenticationMethod(_user,key);
            } else method = new PasswordAuthenticationMethod(_user,_password);
            return (new ConnectionInfo(_host,_port,_user,method) { Timeout=TimeSpan.FromSeconds(12) },key);
        } catch {key?.Dispose();throw;}
    }
    private static string KeyTag(string algorithm, byte[] key)
    {
        // Pin the public-key blob, not the negotiated signature variant (rsa-sha2-256 vs rsa-sha2-512).
        if (key.Length >= 4)
        {
            var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(key);
            if (length is > 0 and <= 128 && length <= key.Length - 4)
                algorithm = Encoding.ASCII.GetString(key,4,(int)length);
        }
        return algorithm + " SHA256:" + Convert.ToBase64String(SHA256.HashData(key)).TrimEnd('=');
    }
    public async Task ConnectAsync()
    {
        Check();
        if (IsConnected) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try {
            Check();
            if (IsConnected) return;
            if(DateTime.UtcNow<_retryAfter) throw new IOException(_lastError);
            Status?.Invoke("connecting");
            await Task.Run(() => {
                Check();
                var (info,key)=Auth();
                using var keyScope=key;
                var client=new SshClient(info) { KeepAliveInterval=TimeSpan.FromSeconds(22) };
                bool declined=false;
                client.HostKeyReceived += (_,e) => {
                    var tag=KeyTag(e.HostKeyName,e.HostKey);
                    e.CanTrust = _approvedKey==tag || (!_disposed && _verify(tag).GetAwaiter().GetResult());
                    if(e.CanTrust) _approvedKey=tag; else declined=true;
                };
                client.ErrorOccurred += (_,e)=>{if(ReferenceEquals(_ssh,client)&&!_disposed) Status?.Invoke("disconnected");};
                try {
                    client.Connect();
                    Check();
                    _shell?.Dispose();
                    _shell=null;
                    _ssh?.Dispose();
                    _ssh=client;
                } catch {
                    client.Dispose();
                    if(declined) throw new IOException("未信任服务器指纹。请核对后重试。");
                    throw;
                }
            }).ConfigureAwait(false);
            _failures=0; _lastError=""; Status?.Invoke("connected");
        } catch(Exception ex) {
            if(!_disposed && DateTime.UtcNow>=_retryAfter) {
                _lastError=ex.Message;
                int n=Math.Min(++_failures,5);
                _retryAfter=DateTime.UtcNow.AddSeconds(ex is Renci.SshNet.Common.SshAuthenticationException ? 60 : 2 << n);
                Status?.Invoke("error:"+ex.Message);
            }
            throw;
        } finally {_gate.Release();}
    }
    public async Task EnsureShellAsync()
    {
        await ConnectAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try {
            Check();
            if(_shell!=null) return;
            var client=_ssh??throw new IOException("未连接");
            ShellStream? stream=null;
            // Install callbacks before enabling the terminal; drain the stream so its receive queue stays bounded.
            stream=await Task.Run(()=>client.CreateShellStream("xterm-256color",(uint)_cols,(uint)_rows,0,0,65536)).ConfigureAwait(false);
            _shell=stream;
            var reader=new StreamReader(stream,new UTF8Encoding(false),false,4096,leaveOpen:true);
            _=Task.Run(()=>{
                try {
                    using(reader) {
                        var chars=new char[4096]; int n;
                        while(!_disposed && (n=reader.Read(chars,0,chars.Length))>0)
                            Output?.Invoke(new string(chars,0,n));
                    }
                } catch (IOException) {} catch(ObjectDisposedException) {}
                finally {
                    if(!_disposed && ReferenceEquals(_shell,stream)) {
                        Interlocked.CompareExchange(ref _shell,null,stream);
                        stream.Dispose();
                        Status?.Invoke(IsConnected ? "shell-closed" : "disconnected");
                    }
                }
            });
        } finally {_gate.Release();}
    }
    public async Task SendAsync(string data)
    {
        if(string.IsNullOrEmpty(data)) return;
        await EnsureShellAsync().ConfigureAwait(false);
        await _gate.WaitAsync().ConfigureAwait(false);
        try {
            Check();
            var shell=_shell??throw new IOException("终端已关闭");
            var bytes=Encoding.UTF8.GetBytes(data);
            await Task.Run(()=>{shell.Write(bytes,0,bytes.Length);shell.Flush();}).ConfigureAwait(false);
        } finally {_gate.Release();}
    }
    public Task ResizeAsync(int cols, int rows)
    {
        _cols=Math.Clamp(cols,2,1000); _rows=Math.Clamp(rows,2,500);
        var sh=_shell;
        return sh==null ? Task.CompletedTask : Task.Run(()=>{
            try {sh.ChangeWindowSize((uint)_cols,(uint)_rows,0,0);}
            catch(ObjectDisposedException){}catch(IOException){}
        });
    }
    public async Task<string> ExecAsync(string command)
    {
        if(string.IsNullOrWhiteSpace(command) || command.Length>65536) throw new ArgumentException("命令为空或超长");
        await ConnectAsync().ConfigureAwait(false);
        var client=_ssh??throw new IOException("未连接");
        return await Task.Run(()=>{
            using var cmd=client.CreateCommand(command);
            cmd.CommandTimeout=TimeSpan.FromSeconds(20);
            var result=cmd.Execute();
            var all=result.Length==0?cmd.Error:result;
            return all.Length<=1048576?all:all[..1048576];
        }).ConfigureAwait(false);
    }
    private async Task<T> WithSftp<T>(Func<SftpClient,T> operation)
    {
        await ConnectAsync().ConfigureAwait(false);
        var approved=_approvedKey;
        if(approved is null) throw new IOException("服务器指纹尚未验证");
        await _transferBound.WaitAsync().ConfigureAwait(false);
        try {
            return await Task.Run(()=>{
                Check();
                var (info,key)=Auth();
                using var keyScope=key;
                using var s=new SftpClient(info) { OperationTimeout=TimeSpan.FromSeconds(40) };
                s.HostKeyReceived += (_,e)=>e.CanTrust=KeyTag(e.HostKeyName,e.HostKey)==approved;
                s.Connect();
                return operation(s);
            }).ConfigureAwait(false);
        } finally {_transferBound.Release();}
    }
    private static string PathArg(string[] args, int i)
    {
        if(i>=args.Length||string.IsNullOrEmpty(args[i])||args[i].Length>8192||args[i].Contains('\0')) throw new ArgumentException("远程路径无效");
        return args[i];
    }
    private static string Modes(Renci.SshNet.Sftp.SftpFileAttributes a)=>a.ToString()??"";
    public async Task<object> SftpAsync(string method,string[] args)
    {
        try {
            return await WithSftp<object>(s=>{
                switch(method) {
                    case "sftpList":
                        var input=args.Length==0?"":args[0];
                        if(input.Length>8192||input.Contains('\0')) throw new ArgumentException("远程路径无效");
                        s.ChangeDirectory(input.Length>0?input:".");
                        string full=s.WorkingDirectory;
                        var entries=s.ListDirectory(full).Where(x=>x.Name!="."&&x.Name!="..").Take(10000)
                            .Select(x=>new {name=x.Name,dir=x.IsDirectory,link=x.IsSymbolicLink,size=x.Length,mtime=new DateTimeOffset(x.LastWriteTimeUtc).ToUnixTimeSeconds(),perms=AccessString(x.Attributes)}).ToArray();
                        return new {ok=true,path=full,entries};
                    case "sftpRead":
                        using(var f=s.OpenRead(PathArg(args,0))) {
                            byte[] b=new byte[262145];int pos=0,n;
                            while(pos<b.Length&&(n=f.Read(b,pos,b.Length-pos))>0) pos+=n;
                            return new {ok=true,text=Encoding.UTF8.GetString(b,0,Math.Min(pos,262144)),truncated=pos>262144};
                        }
                    case "sftpMkdir": s.CreateDirectory(PathArg(args,0));break;
                    case "sftpDelete":
                        var path=PathArg(args,0);
                        var attr=s.GetAttributes(path);
                        if(attr.IsDirectory&&!attr.IsSymbolicLink) s.DeleteDirectory(path);else s.DeleteFile(path);
                        break;
                    case "sftpRename": s.RenameFile(PathArg(args,0),PathArg(args,1));break;
                    default:throw new ArgumentException("不支持的 SFTP 操作");
                }
                return new {ok=true};
            }).ConfigureAwait(false);
        } catch(Exception e) {return new {ok=false,error=e.Message};}
    }
    private static string AccessString(Renci.SshNet.Sftp.SftpFileAttributes a)=>string.Concat(
        a.IsDirectory?'d':a.IsSymbolicLink?'l':'-',a.OwnerCanRead?'r':'-',a.OwnerCanWrite?'w':'-',a.OwnerCanExecute?'x':'-',
        a.GroupCanRead?'r':'-',a.GroupCanWrite?'w':'-',a.GroupCanExecute?'x':'-',a.OthersCanRead?'r':'-',a.OthersCanWrite?'w':'-',a.OthersCanExecute?'x':'-');
    public Task UploadAsync(Stream data,string remoteDir,string name)
    {
        if(string.IsNullOrEmpty(name)||name is "." or ".."||name.IndexOfAny(new[]{'\0','/','\\'})>=0) throw new ArgumentException("文件名无效");
        return WithSftp(s=>{s.UploadFile(data,remoteDir.TrimEnd('/')+"/"+name,canOverride:false);return true;});
    }
    public Task DownloadAsync(string path,Stream data)=>WithSftp(s=>{s.DownloadFile(path,data);return true;});
    private void Check(){if(_disposed)throw new ObjectDisposedException(nameof(SshSession));}
    public void Dispose()
    {
        if(_disposed)return;
        _disposed=true;
        _=Task.Run(async()=>{
            await _gate.WaitAsync().ConfigureAwait(false);
            try{_shell?.Dispose();_shell=null;_ssh?.Dispose();_ssh=null;}
            finally{_gate.Release();}
        });
    }
}
