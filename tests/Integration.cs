using System.Text;
using System.Text.Json;
using SSHDesk;
int port=int.Parse(args[0]);
string key=File.ReadAllText(args[1]);
string? pinned=null;
bool checker(string k){ pinned??=k; return k==pinned && k.Contains("SHA256:"); }
using(var denied=new SshSession("127.0.0.1",port,"fixture","temporary-test-secret","","",_=>Task.FromResult(false))) {
    try {await denied.ConnectAsync();throw new Exception("Must not accept untrusted host");} catch(IOException e) when(e.Message.Contains("指纹")) {}
}
using(var ssh=new SshSession("127.0.0.1",port,"fixture","temporary-test-secret","","",k=>Task.FromResult(checker(k)))) {
    var outText=new StringBuilder();
    ssh.Output+=s=>{lock(outText)outText.Append(s);};
    await ssh.ConnectAsync();
    if(!ssh.IsConnected||(await ssh.ExecAsync("fixture"))!="fixture-ok\n") throw new Exception("exec");
    if(!(await ssh.ExecAsync(File.ReadAllText("Assets/HomeMetrics.sh"))).Contains("SSH_METRICS 17 42")) throw new Exception("metrics");
    await ssh.EnsureShellAsync();
    await ssh.SendAsync("测试🙂\n");await ssh.ResizeAsync(98,32);
    bool shell=false;
    for(int i=0;i<40;i++){ lock(outText){if(outText.ToString().Contains("测试🙂")){shell=true;break;}} await Task.Delay(50); }
    if(!shell) throw new Exception("PTY echo");
    async Task<JsonElement> Call(string m,params string[] a) {
       var v=JsonSerializer.SerializeToElement(await ssh.SftpAsync(m,a));if(!v.GetProperty("ok").GetBoolean())throw new Exception(m+":"+v);return v;
    }
    var list=await Call("sftpList","");
    if(!list.GetProperty("entries").EnumerateArray().Any(x=>x.GetProperty("name").GetString()=="hello.txt"))throw new Exception("SFTP list");
    var preview=await Call("sftpRead","/hello.txt");
    if(preview.GetProperty("text").GetString()!="readable") throw new Exception("SFTP preview");
    await Call("sftpMkdir","/dir");
    await ssh.UploadAsync(new MemoryStream("test data"u8.ToArray()),"/dir","io.txt");
    using var target=new MemoryStream();
    await ssh.DownloadAsync("/dir/io.txt",target);
    if(!target.ToArray().SequenceEqual("test data"u8.ToArray())) throw new Exception("SFTP download");
    await Call("sftpRename","/dir/io.txt","/dir/test.txt");
    await Call("sftpDelete","/dir/test.txt");await Call("sftpDelete","/dir");
}
using var pub=new SshSession("127.0.0.1",port,"fixture","",key,"",k=>Task.FromResult(checker(k)));
await pub.ConnectAsync();
if(!pub.IsConnected)throw new Exception("key auth");
Console.WriteLine("PASS: host rejection + pin, password/key auth, bounded exec, metrics, UTF-8 PTY, resize, SFTP list/read/upload/download/rename/delete/mkdir");
