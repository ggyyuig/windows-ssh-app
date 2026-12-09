import os, io, socket, sys, threading, time, stat
import paramiko
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from cryptography.hazmat.primitives import serialization
KEY=paramiko.RSAKey.generate(2048)
keyfile=sys.argv[1]
CLIENT=Ed25519PrivateKey.generate()
with open(keyfile,'wb') as f: f.write(CLIENT.private_bytes(serialization.Encoding.PEM,serialization.PrivateFormat.OpenSSH,serialization.NoEncryption()))
CLIENT_PUBLIC=CLIENT.public_key().public_bytes(serialization.Encoding.OpenSSH,serialization.PublicFormat.OpenSSH).decode().split()[1]
class Server(paramiko.ServerInterface):
 def get_allowed_auths(self,user):return 'password,publickey'
 def check_auth_password(self,user,password):return paramiko.AUTH_SUCCESSFUL if (user,password)==('fixture','temporary-test-secret') else paramiko.AUTH_FAILED
 def check_auth_publickey(self,user,key):return paramiko.AUTH_SUCCESSFUL if user=='fixture' and key.get_base64()==CLIENT_PUBLIC else paramiko.AUTH_FAILED
 def check_channel_request(self,k,i):return paramiko.OPEN_SUCCEEDED if k=='session' else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED
 def check_channel_pty_request(self,*_): return True
 def check_channel_window_change_request(self,*_): return True
 def check_channel_exec_request(self,ch,cmd):
  def go():
   time.sleep(.08)
   ch.send(b'SSH_METRICS 17 42 1024 2048\n' if b'/proc/stat' in cmd else b'fixture-ok\n')
   ch.send_exit_status(0); ch.close()
  threading.Thread(target=go,daemon=True).start(); return True
 def check_channel_shell_request(self,ch):
  def go():
   time.sleep(.08); ch.send('提示符> '.encode())
   while True:
    try:
     b=ch.recv(4096)
     if not b:return
     ch.send(b)
    except OSError:return
  threading.Thread(target=go,daemon=True).start(); return True
LOCK=threading.RLock(); FILES={'/':'dir','/hello.txt':b'readable'}
class Files(paramiko.SFTPServerInterface):
 def canonicalize(self,path):
  import posixpath
  return posixpath.normpath('/'+path.lstrip('/'))
 def attr(self,p):
  a=paramiko.SFTPAttributes(); v=FILES[p]; a.st_mode=(stat.S_IFDIR|0o755) if isinstance(v,str) else (stat.S_IFREG|0o644);a.st_size=0 if isinstance(v,str) else len(v);a.st_mtime=1700000000;return a
 def stat(self,path):
  path=self.canonicalize(path)
  return self.attr(path) if path in FILES else paramiko.SFTP_NO_SUCH_FILE
 lstat=stat
 def list_folder(self,path):
  path=self.canonicalize(path)
  if path not in FILES:return paramiko.SFTP_NO_SUCH_FILE
  result=[];prefix=path.rstrip('/')+'/'
  for p in list(FILES):
   if p.startswith(prefix) and p!=path and '/' not in p[len(prefix):]:
    a=self.attr(p);a.filename=p[len(prefix):];result.append(a)
  return result
 def open(self,path,flags,attr):
  p=self.canonicalize(path); writing=bool(flags & (os.O_WRONLY|os.O_RDWR))
  if p not in FILES and not writing:return paramiko.SFTP_NO_SUCH_FILE
  if p in FILES and flags & os.O_EXCL:return paramiko.SFTP_FAILURE
  class Handle(paramiko.SFTPHandle):
   def close(self):
    if writing:FILES[p]=self.writefile.getvalue()
    super().close()
  h=Handle(flags)
  if writing:h.writefile=io.BytesIO()
  else:h.readfile=io.BytesIO(FILES[p])
  return h
 def mkdir(self,path,attr):FILES[self.canonicalize(path)]='dir';return paramiko.SFTP_OK
 def rename(self,old,new):FILES[self.canonicalize(new)]=FILES.pop(self.canonicalize(old));return paramiko.SFTP_OK
 def remove(self,path):FILES.pop(self.canonicalize(path),None);return paramiko.SFTP_OK
 rmdir=remove
def handle(sock):
 t=paramiko.Transport(sock);t.add_server_key(KEY);t.set_subsystem_handler('sftp',paramiko.SFTPServer,Files)
 try:
  t.start_server(server=Server())
  channels=[]
  while t.is_active():
   c=t.accept(.4)
   if c:channels.append(c)
 except (EOFError,OSError,paramiko.SSHException): pass
 finally:t.close()
s=socket.socket();s.bind(('127.0.0.1',0));s.listen();print(s.getsockname()[1],flush=True)
while True:
 c,_=s.accept();threading.Thread(target=handle,args=(c,),daemon=True).start()
