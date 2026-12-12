using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using _1RM.Utils;
using _1RM.Service.Ssh;
using _1RM.Utils.Tracing;
using Renci.SshNet;
using Renci.SshNet.Sftp;

namespace _1RM.Model.Protocol.FileTransmit.Transmitters
{
    public class TransmitterSFtp : ITransmitter
    {
        public readonly string Hostname;
        public readonly int Port;
        public readonly string Username;
        public readonly string Password;
        public readonly string SshKeyPath;
        private readonly Task SFtpConnection;
        private readonly CancellationTokenSource _lifetime = new();
        private PrivateKeyFile? _key;
        private AuthenticationMethod? _auth;
        private int _released;
        private SftpClient? _sftp = null;

        public TransmitterSFtp(string host, int port, string username, string key, bool keyIsPassword)
        {
            Hostname = host;
            Port = port;
            Username = username;
            if (keyIsPassword)
            {
                Password = key;
                SshKeyPath = "";
            }
            else
            {
                Password = "";
                SshKeyPath = key;
            }
            SFtpConnection = Task.Run(() => InitClient(_lifetime.Token));
        }

        public async Task Conn()
        {
            await SFtpConnection;
        }

        public bool IsConnected()
        {
            bool isConnected = true;
            lock (this)
            {
                isConnected = _sftp?.IsConnected == true;
            }
            return isConnected;
        }

        public ITransmitter Clone()
        {
            if (!string.IsNullOrWhiteSpace(Password))
                return new TransmitterSFtp(Hostname, Port, Username, Password, true);
            else
                return new TransmitterSFtp(Hostname, Port, Username, SshKeyPath, false);
        }

        public async Task<RemoteItem?> Get(string path)
        {
            await SFtpConnection;
            if (_sftp == null) return null;
            return await Exists(path) ? SftpFile2RemoteItem(_sftp.Get(path)) : null;
        }

        public async Task<List<RemoteItem>> ListDirectoryItems(string path)
        {
            await SFtpConnection;
            var ret = new List<RemoteItem>();
            if (_sftp != null)
            {
                var items = _sftp!.ListDirectory(path);
                var sftpFiles = items as ISftpFile[] ?? items.ToArray();
                if (!sftpFiles.Any())
                    return ret;

                items = sftpFiles.OrderBy(x => x.Name);
                foreach (var item in items)
                {
                    if (item.Name == "." || item.Name == "..")
                        continue;
                    ret.Add(SftpFile2RemoteItem(item));
                }
            }
            return ret;
        }

        public async Task<bool> Exists(string path)
        {
            await SFtpConnection;
            bool ret = false;
            lock (this)
            {
                ret = _sftp?.Exists(path) == true;
            }
            return ret;
        }

        private RemoteItem SftpFile2RemoteItem(ISftpFile item)
        {
            var fn = item.FullName;
            var newItem = new RemoteItem()
            {
                Icon = null,
                IsDirectory = item.IsDirectory,
                Name = item.Name,
                FullName = fn,
                LastUpdate = item.LastWriteTime,
                ByteSize = (ulong)Math.Max(item.Length, 0),
            };
            if (item.IsDirectory)
            {
                newItem.Icon = TransmitItemIconCache.GetDictIcon();
                newItem.ByteSize = 0;
                newItem.FileType = "folder";
                if (item.IsSymbolicLink)
                    newItem.Icon = TransmitItemIconCache.GetDictIcon(Environment.GetFolderPath(Environment.SpecialFolder.Favorites));
            }
            else
            {
                if (item.IsSymbolicLink)
                    newItem.FileType = ".lnk";

                if (item.Name.IndexOf(".", StringComparison.Ordinal) > 0)
                {
                    var ext = item.Name.Substring(item.Name.LastIndexOf(".", StringComparison.Ordinal)).ToLower();
                    newItem.FileType = ext;
                    newItem.Icon = TransmitItemIconCache.GetFileIcon(ext);
                }
                else
                {
                    newItem.Icon = TransmitItemIconCache.GetFileIcon();
                }
            }
            return newItem;
        }

        public async Task Delete(string path)
        {
            await SFtpConnection;
            if (_sftp == null) return;
            var item = await Get(path);
            if (item != null)
            {
                if (item is { IsDirectory: true, IsSymlink: false }) // only delete sub files for normal directory, not symlink
                {
                    var sub = _sftp.ListDirectory(path) ?? Array.Empty<ISftpFile>();
                    foreach (var file in sub)
                    {
                        if (string.IsNullOrWhiteSpace(
                                file.Name
                                    .Replace('.', ' ')
                                    .Replace('\\', ' ')
                                    .Replace('/', ' ')))
                            continue;
                        await Delete((string)file.FullName);
                    }
                    _sftp.DeleteDirectory(path);
                }
                else
                    _sftp.Delete(path);
            }
        }

        public async Task Delete(RemoteItem item)
        {
            await Delete(item.FullName);
        }

        public async Task CreateDirectory(string path)
        {
            await SFtpConnection;
            if (_sftp == null) return;
            if (_sftp.Exists(path) == false)
                _sftp.CreateDirectory(path);
        }

        public async Task RenameFile(string path, string newPath)
        {
            await SFtpConnection;
            if (_sftp == null) return;
            if (_sftp != null && path != newPath && await Exists(path) == true)
                _sftp.RenameFile(path, newPath);
        }

        public async Task UploadFile(string localFilePath, string saveToRemotePath, Action<ulong> writeCallBack, CancellationToken cancellationToken)
        {
            var fi = new FileInfo(localFilePath);
            if (fi?.Exists != true)
                return;

            await SFtpConnection;
            if (_sftp == null) return;
            try
            {
                // check parent
                if (saveToRemotePath.LastIndexOf("/", StringComparison.Ordinal) > 0)
                {
                    var parent = saveToRemotePath.Substring(0,
                        saveToRemotePath.LastIndexOf("/", StringComparison.Ordinal));
                    if (_sftp.Exists(parent) == false)
                        _sftp.CreateDirectory(parent);
                }

                using var fileStream = File.OpenRead(fi.FullName);
                if (!fileStream.CanRead)
                    return;

                _sftp.UploadFile(fileStream, saveToRemotePath, obj =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        LocalDiagnostics.Record(LocalDiagnostics.Level.Debug);
                        fileStream.Close();
                        fileStream.Dispose();
                    }
                    writeCallBack?.Invoke(obj);
                });
            }
            catch (Exception)
            {
                if (cancellationToken.IsCancellationRequested == false)
                    throw;
            }
        }

        public async Task DownloadFile(string remoteFilePath, string saveToLocalPath, Action<ulong> readCallBack, CancellationToken cancellationToken)
        {
            await SFtpConnection;
            if (_sftp == null) return;
            try
            {
                var fi = new FileInfo(saveToLocalPath);
                if (fi.Exists)
                    fi.Delete();
                if (fi?.Directory?.Exists == false)
                    fi.Directory.Create();
                using var fileStream = File.OpenWrite(saveToLocalPath);
                if (!fileStream.CanWrite)
                    return;

                _sftp.DownloadFile(remoteFilePath, fileStream, obj =>
                {
                    if (cancellationToken.IsCancellationRequested)
                        fileStream.Close();
                    readCallBack?.Invoke(obj);
                });
            }
            catch (Exception)
            {
                if (cancellationToken.IsCancellationRequested == false)
                    throw;
            }
        }

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            _lifetime.Cancel();
            lock (this)
            {
                _sftp?.Dispose();
                _sftp = null;
                _auth?.Dispose();
                _key?.Dispose();
            }
            _ = SFtpConnection.ContinueWith(_ => _lifetime.Dispose(), TaskScheduler.Default);
        }

        private async Task InitClient(CancellationToken token)
        {
            var endpoint = SshEndpoint.Parse(Hostname, Port);
            var pin = new SshLocalHostPins().Read(endpoint)
                ?? throw new SshHostTrustException("Review the SFTP host key before connecting.");
            PrivateKeyFile? key = null;
            AuthenticationMethod? auth = null;
            SftpClient? client = null;
            try
            {
                if (!string.IsNullOrEmpty(SshKeyPath))
                {
                    using var login = new SshLogin("", SshDeviceCredentials.ReadSelectedKey(SshKeyPath));
                    using var stream = new MemoryStream(login.Key!, writable: false);
                    key = new PrivateKeyFile(stream);
                    auth = new PrivateKeyAuthenticationMethod(Username, key);
                }
                else auth = new PasswordAuthenticationMethod(Username, Password);
                client = await NativeSshSession.ConnectVerifiedAsync(endpoint.Host, endpoint.Port, Username, auth,
                    pin, info => new SftpClient(info), token).ConfigureAwait(false);
                lock (this)
                {
                    token.ThrowIfCancellationRequested();
                    _key = key;
                    _auth = auth;
                    _sftp = client;
                    key = null;
                    auth = null;
                    client = null;
                }
            }
            finally
            {
                client?.Dispose();
                auth?.Dispose();
                key?.Dispose();
            }
        }
    }
}
