using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace UsbRefresh {
    internal static class Native {
        internal const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x10000, ReadAttrs = 0x80;
        internal const int MissingFile = 2, MissingPath = 3;
        [StructLayout(LayoutKind.Sequential)]
        internal struct Info {
            internal uint Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Modified;
            internal uint Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
            internal long Size { get { return ((long)SizeHigh << 32) | SizeLow; } }
        }
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        static extern bool CreateDirectory(string path, IntPtr security);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle file, out Info info);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool SetFileTime(SafeFileHandle file, ref System.Runtime.InteropServices.ComTypes.FILETIME creation, ref System.Runtime.InteropServices.ComTypes.FILETIME access, ref System.Runtime.InteropServices.ComTypes.FILETIME write);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, IntPtr info, uint length);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        static extern bool GetVolumeNameForVolumeMountPoint(string path, StringBuilder volume, int capacity);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool FlushFileBuffers(SafeFileHandle file);

        internal static string VolumeName(string root) {
            var name = new StringBuilder(80);
            if (!GetVolumeNameForVolumeMountPoint(root, name, name.Capacity)) throw Error("辨識磁碟區", root);
            return name.ToString();
        }
        internal static void MakeDirectory(string path) {
            if (!CreateDirectory(path, IntPtr.Zero)) throw Error("建立交易資料夾", path);
        }
        internal static SafeFileHandle Open(string path, uint access, uint share, bool directory, bool create, bool writeThrough, bool optional) {
            const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000, through = 0x80000000;
            var handle = CreateFile(path, access, share, IntPtr.Zero, create ? 1u : 3u,
                openReparsePoint | (directory ? backupSemantics : 0u) | (writeThrough ? through : 0u), IntPtr.Zero);
            if (handle.IsInvalid) {
                int code = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (optional && (code == MissingFile || code == MissingPath)) return null;
                throw Error("開啟", path, code);
            }
            try {
                var info = Stat(handle);
                uint expected = directory ? 0x10u : 0u;
                if ((info.Attributes & (0x10u | 0x400u)) != expected) throw new IOException("項目類型已變更或是重新解析點：" + path);
                return handle;
            } catch { handle.Dispose(); throw; }
        }
        internal static Info Stat(SafeFileHandle file) {
            Info info;
            if (!GetFileInformationByHandle(file, out info)) throw Error("取得檔案資訊", "");
            return info;
        }
        internal static void CopyTimes(SafeFileHandle file, Info info) {
            if (!SetFileTime(file, ref info.Created, ref info.Accessed, ref info.Modified)) throw Error("保存檔案時間", "");
        }
        internal static void Flush(SafeFileHandle file) {
            if (!FlushFileBuffers(file)) throw Error("寫入磁碟", "");
        }
        internal static void Rename(SafeFileHandle file, string destination) {
            byte[] name = Encoding.Unicode.GetBytes(destination);
            int lenOffset = IntPtr.Size * 2;
            int nameOffset = lenOffset + 4;
            int size = nameOffset + name.Length + 2;
            var memory = Marshal.AllocHGlobal(size);
            try {
                for (int offset = 0; offset < nameOffset; offset += 4) Marshal.WriteInt32(memory, offset, 0);
                Marshal.WriteInt32(memory, lenOffset, name.Length);
                Marshal.Copy(name, 0, IntPtr.Add(memory, nameOffset), name.Length);
                Marshal.WriteInt16(memory, size - 2, 0);
                if (!SetFileInformationByHandle(file, 3, memory, (uint)size)) throw Error("重新命名", destination);
            } finally { Marshal.FreeHGlobal(memory); }
        }
        internal static void DeleteOnClose(SafeFileHandle file) {
            var memory = Marshal.AllocHGlobal(1);
            try {
                Marshal.WriteByte(memory, 1);
                if (!SetFileInformationByHandle(file, 4, memory, 1)) throw Error("清除交易檔", "");
            } finally { Marshal.FreeHGlobal(memory); }
        }
        static IOException Error(string action, string path) { return Error(action, path, Marshal.GetLastWin32Error()); }
        static IOException Error(string action, string path, int code) {
            var error = new Win32Exception(code);
            return new IOException(action + "失敗 [" + code + "] " + path + " " + error.Message, error);
        }
    }

    internal sealed class Target {
        internal readonly string Root, Folder, Volume, Label, Format;
        internal readonly uint Serial;
        internal Target(string folder, bool test) {
            Folder = Path.GetFullPath(folder);
            Root = Path.GetPathRoot(Folder);
            if (Root.Length != 3 || Root[1] != ':') throw new IOException("請選擇本機 USB 磁碟。");
            Folder = Folder.Length == Root.Length ? Root : Folder.TrimEnd('\\');
            var drive = new DriveInfo(Root);
            Format = drive.DriveFormat;
            Label = drive.VolumeLabel;
            if (!test && (drive.DriveType != DriveType.Removable || (Format != "FAT32" && Format != "exFAT")))
                throw new IOException("此版本只開放 Windows 辨識為卸除式磁碟的 FAT32 或 exFAT 隨身碟。");
            Volume = Native.VolumeName(Root);
            using (var handle = Native.Open(Root, Native.ReadAttrs, 3, true, false, false, false))
                Serial = Native.Stat(handle).Serial;
            using (Guard(Folder)) { }
        }
        internal void CheckVolume() {
            if (!String.Equals(Volume, Native.VolumeName(Root), StringComparison.OrdinalIgnoreCase))
                throw new IOException("磁碟區已更換，作業停止。");
        }
        internal void CheckHandle(SafeFileHandle handle) {
            if (Native.Stat(handle).Serial != Serial) throw new IOException("開啟項目的磁碟區序號不符。");
        }
        internal DirectoryGuard Guard(string directory) { return new DirectoryGuard(this, directory); }
    }

    internal sealed class DirectoryGuard : IDisposable {
        readonly List<SafeFileHandle> handles = new List<SafeFileHandle>();
        internal DirectoryGuard(Target target, string directory) {
            if (!directory.StartsWith(target.Root, StringComparison.OrdinalIgnoreCase)) throw new IOException("資料夾不在所選磁碟區。");
            string current = target.Root;
            try {
                target.CheckVolume();
                Add(target, current);
                foreach (string part in directory.Substring(current.Length).Split(new[] {'\\'}, StringSplitOptions.RemoveEmptyEntries)) {
                    current = Path.Combine(current, part);
                    Add(target, current);
                }
                target.CheckVolume();
            } catch { Dispose(); throw; }
        }
        void Add(Target target, string path) {
            var handle = Native.Open(path, Native.ReadAttrs, 3, true, false, false, false);
            handles.Add(handle);
            target.CheckHandle(handle);
        }
        public void Dispose() {
            for (int i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
        }
    }

    internal sealed class Plan {
        internal readonly List<string> Files = new List<string>();
        internal readonly List<string> Pending = new List<string>();
        internal long Bytes, Largest;
        internal int Skipped;
    }

    internal static class Engine {
        internal const string Prefix = ".usbrefresh-";
        const string Candidate = "new.tmp", Backup = "original.bak", Record = "ready.bin";
        const int JournalVersion = 0x31525355;
        const int Block = 1024 * 1024, StreamBuffer = 32 * 1024;
        [ThreadStatic] static byte[] transferBuffer;
        static readonly FileAttributes Unsupported = FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.ReparsePoint |
            FileAttributes.Encrypted | FileAttributes.Compressed | FileAttributes.Offline | FileAttributes.SparseFile;
        internal static bool IsTransaction(string name) {
            Guid id;
            return name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name.Substring(Prefix.Length), "N", out id);
        }
        internal static Plan Scan(Target target, CancellationToken token, Action<string> log) {
            var plan = new Plan();
            var directories = new Stack<string>();
            directories.Push(target.Folder);
            foreach (string component in target.Folder.Substring(target.Root.Length).Split('\\'))
                if (IsTransaction(component)) throw new IOException("請選取交易資料夾的上層。");
            while (directories.Count > 0) {
                token.ThrowIfCancellationRequested();
                string directory = directories.Pop();
                if (directory.Length > 195) {
                    plan.Skipped++;
                    log("略過路徑過長的資料夾　" + directory);
                    continue;
                }
                using (target.Guard(directory)) {
                    foreach (string path in Directory.EnumerateFileSystemEntries(directory)) {
                        token.ThrowIfCancellationRequested();
                        string name = Path.GetFileName(path);
                        if (path.Length > 245 || name.EndsWith(".") || name.EndsWith(" ")) {
                            plan.Skipped++;
                            log("略過特殊名稱或過長路徑　" + path);
                            continue;
                        }
                        var flags = File.GetAttributes(path);
                        if ((flags & FileAttributes.Directory) != 0) {
                            if (IsTransaction(name)) { plan.Pending.Add(path); log("待復原　" + path); }
                            else if ((flags & (FileAttributes.System | FileAttributes.ReparsePoint | FileAttributes.Offline)) == 0 &&
                                !name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) &&
                                !name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)) directories.Push(path);
                            else { plan.Skipped++; log("略過系統或特殊資料夾　" + path); }
                            continue;
                        }
                        if ((flags & Unsupported) != 0) {
                            plan.Skipped++;
                            log("略過特殊屬性　" + path);
                            continue;
                        }
                        long length = new FileInfo(path).Length;
                        if (length == 0) { plan.Skipped++; continue; }
                        plan.Files.Add(path);
                        plan.Bytes = checked(plan.Bytes + length);
                        plan.Largest = Math.Max(plan.Largest, length);
                    }
                }
            }
            return plan;
        }

        internal static void RequireSpace(Target target, long length) {
            const long reserve = 8 * 1024 * 1024;
            target.CheckVolume();
            long free = new DriveInfo(target.Root).AvailableFreeSpace;
            if (free < reserve || length > free - reserve)
                throw new IOException("USB 空間不足，需要目前檔案大小加上 8 MiB 餘裕。");
        }

        internal static long Refresh(Target target, string path, CancellationToken token, Action<string, long, long> progress, Action<string> checkpoint) {
            token.ThrowIfCancellationRequested();
            string parent = Path.GetDirectoryName(path);
            string transaction = Path.Combine(parent, Prefix + Guid.NewGuid().ToString("N"));
            string candidate = Path.Combine(transaction, Candidate);
            string backup = Path.Combine(transaction, Backup);
            string record = Path.Combine(transaction, Record);
            Native.Info originalInfo;
            byte[] expected;
            using (target.Guard(parent))
            using (var original = Native.Open(path, Native.Read | Native.Delete, 0, false, false, false, false)) {
                target.CheckHandle(original);
                originalInfo = Native.Stat(original);
                if (((FileAttributes)originalInfo.Attributes & Unsupported) != 0 || originalInfo.Links > 1 || originalInfo.Size <= 0)
                    throw new IOException("檔案在掃描後變成空檔、特殊屬性或具有多個連結。");
                RequireSpace(target, originalInfo.Size);
                Native.MakeDirectory(transaction);
                bool committed = false;
                bool candidateOwned = false;
                try {
                    using (target.Guard(transaction)) {
                        using (var fresh = Native.Open(candidate, Native.Read | Native.Write, 0, false, true, true, false))
                        using (var originalRead = new SafeFileHandle(original.DangerousGetHandle(), false))
                        using (var input = new FileStream(originalRead, FileAccess.Read, StreamBuffer, false))
                        using (var output = new FileStream(fresh, FileAccess.ReadWrite, StreamBuffer, false)) {
                            candidateOwned = true;
                            target.CheckHandle(fresh);
                            expected = Hash(input, output, originalInfo.Size, token, progress, "重寫");
                            output.Flush(true);
                            Native.CopyTimes(fresh, originalInfo);
                            Native.Flush(fresh);
                            FileAttributes flags = (FileAttributes)originalInfo.Attributes & (FileAttributes.Hidden | FileAttributes.Archive);
                            Attributes(fresh, flags);
                            Native.Flush(fresh);
                            Complete(target, original, candidate, backup, record, path, expected, originalInfo.Size,
                                token, progress, checkpoint, ref committed, ref candidateOwned, output);
                        }
                    }
                    target.CheckVolume();
                    ClearJournal(record, transaction);
                } catch {
                    if (!committed) TryCleanUncommitted(target, record, candidate, transaction, candidateOwned);
                    throw;
                }
            }
            return originalInfo.Size;
        }

        static void Complete(Target target, SafeFileHandle original, string candidate, string backup, string record,
            string path, byte[] expected, long length, CancellationToken token, Action<string, long, long> progress,
            Action<string> checkpoint, ref bool committed, ref bool candidateOwned, FileStream output) {
            output.Dispose();
            using (var staged = Native.Open(candidate, Native.Read | Native.Delete, 0, false, false, false, false))
            using (var stageRead = new FileStream(staged, FileAccess.Read, StreamBuffer, false)) {
                target.CheckHandle(staged);
                RequireHash(stageRead, expected, length, token, progress, "驗證暫存檔");
                WriteJournal(record, Path.GetFileName(path), expected, length);
                token.ThrowIfCancellationRequested();
                target.CheckVolume();
                if (checkpoint != null) checkpoint("ready");
                committed = true;
                Native.Rename(original, backup);
                if (checkpoint != null) checkpoint("backup");
                Native.Rename(staged, path);
                candidateOwned = false;
                stageRead.Dispose();
                if (checkpoint != null) checkpoint("promoted");
                using (var final = Native.Open(path, Native.Read, 0, false, false, false, false))
                using (var read = new FileStream(final, FileAccess.Read, StreamBuffer, false)) {
                    target.CheckHandle(final);
                    RequireHash(read, expected, length, CancellationToken.None, progress, "驗證正式檔");
                    if (checkpoint != null) checkpoint("verified");
                    Native.DeleteOnClose(original);
                    original.Dispose();
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BasicInfo {
            internal long Creation, Access, Modified, Change;
            internal uint Attributes;
        }
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref BasicInfo info, uint length);
        static void Attributes(SafeFileHandle handle, FileAttributes flags) {
            var info = new BasicInfo { Attributes = flags == 0 ? 0x80u : (uint)flags };
            if (!SetFileInformationByHandle(handle, 0, ref info, (uint)Marshal.SizeOf(typeof(BasicInfo))))
                throw new IOException("保存檔案屬性失敗。", new Win32Exception(Marshal.GetLastWin32Error()));
        }

        static byte[] Hash(FileStream input, FileStream output, long length, CancellationToken token, Action<string, long, long> progress, string phase) {
            if (input.Length != length) throw new IOException("檔案長度不符。");
            byte[] buffer = transferBuffer ?? (transferBuffer = new byte[Block]);
            using (var sha = SHA256.Create()) {
                long total = 0;
                while (true) {
                    token.ThrowIfCancellationRequested();
                    int count = input.Read(buffer, 0, buffer.Length);
                    if (count == 0) break;
                    if (output != null) output.Write(buffer, 0, count);
                    sha.TransformBlock(buffer, 0, count, null, 0);
                    total += count;
                    progress(phase, total, length);
                }
                if (total != length) throw new IOException("實際讀取的檔案長度不符。");
                sha.TransformFinalBlock(buffer, 0, 0);
                return sha.Hash;
            }
        }
        static void RequireHash(FileStream input, byte[] expected, long length, CancellationToken token,
            Action<string, long, long> progress, string phase) {
            byte[] actual = Hash(input, null, length, token, progress, phase);
            for (int i = 0; i < expected.Length; i++) if (expected[i] != actual[i])
                throw new IOException(phase + "失敗，SHA-256 不符。");
        }

        static void WriteJournal(string path, string name, byte[] digest, long size) {
            using (var handle = Native.Open(path, Native.Write, 0, false, true, true, false))
            using (var stream = new FileStream(handle, FileAccess.Write, 4096, false))
            using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), true)) {
                writer.Write(JournalVersion);
                writer.Write(name);
                writer.Write(size);
                writer.Write(digest);
                writer.Flush();
                stream.Flush(true);
            }
        }
        static void ReadJournal(string path, out string name, out byte[] digest, out long length) {
            using (var handle = Native.Open(path, Native.Read, 1, false, false, false, false))
            using (var stream = new FileStream(handle, FileAccess.Read, 4096, false))
            using (var reader = new BinaryReader(stream, new UTF8Encoding(false, true))) {
                if (stream.Length > 1200 || reader.ReadInt32() != JournalVersion) throw new IOException("復原紀錄格式不符。");
                name = reader.ReadString();
                length = reader.ReadInt64();
                digest = reader.ReadBytes(32);
                if (name.Length == 0 || name.Length > 255 || name.EndsWith(".") || name.EndsWith(" ") ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || IsTransaction(name) ||
                    digest.Length != 32 || length <= 0 || stream.Position != stream.Length)
                    throw new IOException("復原紀錄不完整。");
            }
        }

        internal static void Recover(Target target, string transaction, CancellationToken token, Action<string, long, long> progress) {
            token.ThrowIfCancellationRequested();
            if (!IsTransaction(Path.GetFileName(transaction))) throw new IOException("交易資料夾名稱不符。");
            string parent = Path.GetDirectoryName(transaction);
            string record = Path.Combine(transaction, Record);
            string backup = Path.Combine(transaction, Backup);
            string candidate = Path.Combine(transaction, Candidate);
            using (target.Guard(transaction)) {
                string name;
                byte[] digest;
                long length;
                ReadJournal(record, out name, out digest, out length);
                string path = Path.Combine(parent, name);
                using (var original = Native.Open(path, Native.Read, 0, false, false, false, true))
                using (var saved = Native.Open(backup, Native.Read | Native.Delete, 0, false, false, false, true))
                using (var staged = Native.Open(candidate, Native.Read | Native.Delete, 0, false, false, false, true)) {
                    if (original != null) Verify(target, original, digest, length, token, progress, "驗證現有檔");
                    if (saved != null) Verify(target, saved, digest, length, token, progress, "驗證原始副本");
                    if (staged != null) Verify(target, staged, digest, length, token, progress, "驗證暫存檔");
                    if (original == null && saved == null) throw new IOException("找不到可確認的原始副本，保留交易資料夾。");
                    token.ThrowIfCancellationRequested();
                    target.CheckVolume();
                    if (original == null) Native.Rename(saved, path);
                    else if (saved != null) Native.DeleteOnClose(saved);
                    if (staged != null) Native.DeleteOnClose(staged);
                }
            }
            target.CheckVolume();
            ClearJournal(record, transaction);
        }

        static void Verify(Target target, SafeFileHandle handle, byte[] digest, long length,
            CancellationToken token, Action<string, long, long> progress, string phase) {
            target.CheckHandle(handle);
            // A borrowed handle keeps the exclusive lock and DELETE access in the calling scope.
            using (var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), false))
            using (var stream = new FileStream(borrowed, FileAccess.Read, StreamBuffer, false)) {
                RequireHash(stream, digest, length, token, progress, phase);
            }
            GC.KeepAlive(handle);
        }
        static void ClearJournal(string record, string transaction) {
            // Unexpected files are never deleted.
            foreach (string entry in Directory.EnumerateFileSystemEntries(transaction))
                if (!String.Equals(entry, record, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("交易資料夾含有保留資料：" + transaction);
            File.Delete(record);
            Directory.Delete(transaction, false);
        }
        static void TryCleanUncommitted(Target target, string record, string candidate, string transaction, bool candidateOwned) {
            try {
                using (target.Guard(transaction)) {
                    if (candidateOwned) File.Delete(candidate);
                }
                ClearJournal(record, transaction);
            } catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
