using System.Net;
using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Sftp;
using Sezika.Tooling;

namespace Sezika.RemoteTool;

// Windows OpenSSH exposes absolute drive paths through the SFTP /C:/ namespace.
// Keep this isolated from the POSIX worker and its portable path contract.
internal static class WindowsExchange
{
    private const string Root = "C:/ProgramData/Sezika/foundation-";
    private const int Ceiling = 160 * 1024 * 1024;

    internal static async Task<int> RunAsync(string[] args)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += handler;
        var phase = "arguments";
        try
        {
            StartupGate.Wait(stop.Token);
            if (args.Length != 19 || args.Any(a => a.Length is < 1 or > 1024)) throw new ArgumentException();
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 1; i < args.Length; i += 2) options.Add(args[i], args[i + 1]);
            var seconds = int.Parse(options["--timeout-seconds"]);
            var port = int.Parse(options["--port"]);
            var address = IPAddress.Parse(options["--host"]);
            var user = options["--user"];
            var pin = options["--pin"];
            var expected = Convert.FromHexString(options["--sha256"]);
            var keyPath = options["--key-file"];
            var path = options["--remote"];
            var put = args[0] == "windows-put";
            if (seconds is < 1 or > 1800 || port is < 1 or > 65535 || user != "admin" || expected.Length != 32 ||
                !Path.IsPathFullyQualified(keyPath) || !path.StartsWith(Root, StringComparison.Ordinal) || path.Length > 240)
                throw new ArgumentException();
            RemotePaths.Pin(pin);
            var names = path[3..].Split('/');
            if (names.Length is < 4 or > 16 || names[2].Length <= "foundation-".Length ||
                names.Any(n => n.Length is < 1 or > 128 || n.EndsWith('.') ||
                n.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')) ||
                n.Split('.')[0].ToUpperInvariant() is "CON" or "PRN" or "NUL" or "AUX" ||
                n.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && n.Length >= 4 && char.IsAsciiDigit(n[3]) ||
                n.StartsWith("LPT", StringComparison.OrdinalIgnoreCase) && n.Length >= 4 && char.IsAsciiDigit(n[3])))
                throw new ArgumentException();
            stop.CancelAfter(TimeSpan.FromSeconds(seconds));
            var token = stop.Token;
            var budget = new Budget(seconds, null, token);
            var local = Path.GetFullPath(options["--local"]);
            SafePaths.NoLinks(keyPath, budget);
            SafePaths.NoLinks(local, budget);
            RegularFiles.Require(keyPath, budget);
            if (string.Equals(Path.GetFullPath(keyPath), local, StringComparison.OrdinalIgnoreCase) ||
                new FileInfo(keyPath).Length is < 32 or > 16384)
                throw new InvalidDataException();
            phase = "local";
            var existing = Path.Exists(local);
            var bytes = put || existing ? await ReadLocalAsync(local, expected, budget, token) : null;
            phase = "authentication";
            using var key = new PrivateKeyFile(keyPath);
            using var authentication = new PrivateKeyAuthenticationMethod(user, key);
            var info = new ConnectionInfo(address.ToString(), port, user, authentication)
            { Timeout = TimeSpan.FromSeconds(Math.Min(seconds, 15)) };
            var algorithm = info.HostKeyAlgorithms["ssh-ed25519"];
            info.HostKeyAlgorithms.Clear();
            info.HostKeyAlgorithms.Add("ssh-ed25519", algorithm);
            using var client = new SftpClient(info)
            { OperationTimeout = TimeSpan.FromSeconds(Math.Min(seconds, 30)), BufferSize = 65536 };
            client.HostKeyReceived += (_, k) => k.CanTrust = RemotePaths.MatchesPin(pin, k.HostKey);
            await client.ConnectAsync(token);
            phase = "remote path";
            string parent = "/C:/";
            for (var i = 0; i < names.Length - 1; i++)
            {
                budget.Check();
                var attrs = await ChildAsync(client, parent, names[i], token);
                var next = parent + names[i];
                if (attrs == null && put && i >= 2)
                {
                    await client.CreateDirectoryAsync(next, token);
                    attrs = await ChildAsync(client, parent, names[i], token);
                }
                if (attrs?.IsDirectory != true) throw new DirectoryNotFoundException();
                parent = next + "/";
            }
            var remote = parent + names[^1];
            var leaf = await ChildAsync(client, parent, names[^1], token);
            using var progress = new Timer(_ => Console.WriteLine("Windows SFTP in progress"),
                null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
            if (put && leaf == null)
            {
                phase = "upload";
                var name = Guid.NewGuid().ToString("N") + ".part";
                var part = parent + name;
                if (await ChildAsync(client, parent, name, token) != null) throw new IOException();
                var uploaded = false;
                try
                {
                    using var source = new MemoryStream(bytes!, false);
                    await client.UploadFileAsync(source, part, false, null, token);
                    uploaded = true;
                    budget.Check();
                    await client.RenameFileAsync(part, remote, token);
                }
                catch
                {
                    // An interrupted upload may not have acquired its exclusive handle.
                    // Preserve uncertain state rather than deleting another writer's bytes.
                    if (uploaded)
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        try
                        {
                            var item = await ChildAsync(client, parent, name, cleanup.Token);
                            if (item?.IsRegularFile == true && item.Size == bytes!.Length)
                                await client.DeleteFileAsync(part, cleanup.Token);
                            else if (item != null) Console.Error.WriteLine($"Preserved uncertain upload {part}");
                        }
                        catch (Exception) { Console.Error.WriteLine($"Verify pending upload {part}"); }
                    }
                    else Console.Error.WriteLine($"Verify interrupted upload {part}");
                    throw;
                }
                leaf = await ChildAsync(client, parent, names[^1], token);
            }
            phase = "remote readback";
            if (leaf == null || !leaf.IsRegularFile || leaf.Size is < 1 or > Ceiling ||
                (bytes != null && bytes.Length != leaf.Size)) throw new InvalidDataException();
            // A fixed-size backing array prevents an expanding remote file from growing the sink.
            bytes = new byte[checked((int)leaf.Size)];
            using (var sink = new MemoryStream(bytes, writable: true))
            {
                await client.DownloadFileAsync(remote, sink, token);
                if (sink.Position != leaf.Size || !SHA256.HashData(bytes).AsSpan().SequenceEqual(expected))
                    throw new InvalidDataException();
            }
            budget.Check();
            if (!put && !existing)
            {
                phase = "local readback";
                var part = local + "." + Guid.NewGuid().ToString("N") + ".part";
                SafePaths.NoLinks(part, budget);
                var owned = false;
                try
                {
                    await using (var target = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        owned = true;
                        await target.WriteAsync(bytes, token);
                    }
                    await ReadLocalAsync(part, expected, budget, token);
                    File.Move(part, local, overwrite: false);
                    owned = false;
                }
                finally
                {
                    if (owned)
                    {
                        var cleanup = new Budget(5, null, CancellationToken.None);
                        SafePaths.NoLinks(part, cleanup);
                        RegularFiles.Require(part, cleanup);
                        File.Delete(part);
                    }
                }
            }
            budget.Check();
            Console.WriteLine($"PASS {args[0]} bytes={leaf.Size} sha256={Convert.ToHexStringLower(expected)}");
            return 0;
        }
        catch (OperationCanceledException) { Console.Error.WriteLine($"Cancelled during {phase}."); return 124; }
        catch (Exception ex) { Console.Error.WriteLine($"Windows SFTP {phase} failed ({ex.GetType().Name})."); return 1; }
        finally { Console.CancelKeyPress -= handler; }
    }

    private static async Task<byte[]> ReadLocalAsync(string path, byte[] sha, Budget budget, CancellationToken token)
    {
        RegularFiles.Require(path, budget);
        await using var file = File.OpenRead(path);
        if (file.Length is < 1 or > Ceiling) throw new InvalidDataException();
        var bytes = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(bytes, token);
        if (file.Length != bytes.Length || !SHA256.HashData(bytes).AsSpan().SequenceEqual(sha))
            throw new InvalidDataException();
        return bytes;
    }

    private static async Task<SftpFileAttributes?> ChildAsync(SftpClient client, string parent, string name, CancellationToken token)
    {
        int count = 0;
        SftpFileAttributes? result = null;
        await foreach (var entry in client.ListDirectoryAsync(parent, token))
        {
            token.ThrowIfCancellationRequested();
            if (++count > 4096) throw new IOException("SFTP directory entry cap.");
            if (!entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (result != null || entry.IsSymbolicLink || (!entry.IsDirectory && !entry.IsRegularFile))
                throw new InvalidDataException();
            result = entry.Attributes;
        }
        return result;
    }
}
