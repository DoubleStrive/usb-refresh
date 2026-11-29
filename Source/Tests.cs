using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using UsbRefresh;

internal static class Tests {
    static readonly Action<string, long, long> Quiet = delegate { };
    static string DataPath(string directory) { return Path.Combine(directory, "資料-測試.bin"); }
    static void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
    [STAThread]
    static void Main(string[] args) {
        if (args.Length == 2 && args[0] == "--interrupt") {
            var target = new Target(args[1], true);
            Engine.Refresh(target, DataPath(args[1]), CancellationToken.None, Quiet,
                step => { if (step == Environment.GetEnvironmentVariable("USB_REFRESH_TEST_PHASE")) Process.GetCurrentProcess().Kill(); });
            Environment.Exit(0);
        }
        string root = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(root);
        using (var window = new MainWindow()) {
            Assert(window.Handle != IntPtr.Zero && window.Text == "USB Refresh", "Cannot create main window");
        }
        Console.WriteLine("PASS window");
        Run(root, "normal", (dir, target, data) => {
            var file = DataPath(dir);
            var stamp = new DateTime(2021, 1, 8, 10, 30, 22, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(file, stamp);
            File.SetCreationTimeUtc(file, stamp);
            File.SetAttributes(file, FileAttributes.Hidden | FileAttributes.Archive);
            Assert(Engine.Refresh(target, file, CancellationToken.None, Quiet, null) == data.Length, "Unexpected length");
            Check(file, data);
            Assert(File.GetLastWriteTimeUtc(file) == stamp, "Modified time changed");
            Assert(File.GetCreationTimeUtc(file) == stamp, "Creation time changed");
            Assert((File.GetAttributes(file) & (FileAttributes.Hidden | FileAttributes.Archive)) ==
                (FileAttributes.Hidden | FileAttributes.Archive), "Attributes changed");
            Assert(Pending(target).Length == 0, "Unexpected pending files");
        });
        Run(root, "cancel", (dir, target, data) => {
            using (var stop = new CancellationTokenSource()) {
                bool cancelled = false;
                try { Engine.Refresh(target, DataPath(dir), stop.Token, (phase, done, total) => stop.Cancel(), null); }
                catch (OperationCanceledException) { cancelled = true; }
                Assert(cancelled, "Cancellation was ignored");
            }
            Check(DataPath(dir), data);
            Assert(Pending(target).Length == 0, "Cancelled transaction left files");
        });
        Run(root, "locked", (dir, target, data) => {
            using (File.Open(DataPath(dir), FileMode.Open, FileAccess.Write, FileShare.Read))
                MustFail(() => Engine.Refresh(target, DataPath(dir), CancellationToken.None, Quiet, null));
            Check(DataPath(dir), data);
            Assert(Pending(target).Length == 0, "Locked transaction left files");
        });
        Run(root, "verification_failure", (dir, target, data) => {
            MustFail(() => Engine.Refresh(target, DataPath(dir), CancellationToken.None, Quiet, phase => {
                if (phase == "promoted")
                    using (var file = new FileStream(DataPath(dir), FileMode.Open, FileAccess.Write, FileShare.None))
                        file.WriteByte((byte)(data[0] ^ 0xff));
            }));
            string transaction = Pending(target)[0];
            MustFail(() => Engine.Recover(target, transaction, CancellationToken.None, Quiet));
            Check(Path.Combine(transaction, "original.bak"), data);
            using (var current = File.OpenRead(DataPath(dir))) Assert(current.ReadByte() == (data[0] ^ 0xff), "Modified file was overwritten");
        });
        foreach (string stage in new[] { "ready", "backup", "promoted", "verified" }) {
            Run(root, "kill_" + stage, (dir, target, data) => {
                var start = new ProcessStartInfo(typeof(Tests).Assembly.Location, "--interrupt \"" + dir + "\"");
                start.UseShellExecute = false;
                start.EnvironmentVariables["USB_REFRESH_TEST_PHASE"] = stage;
                using (var process = Process.Start(start)) {
                    Assert(process.WaitForExit(15000), "Child hung");
                    Assert(process.ExitCode != 0, "Child unexpectedly finished");
                }
                string transaction = Pending(target)[0];
                Engine.Recover(target, transaction, CancellationToken.None, Quiet);
                Check(DataPath(dir), data);
                Assert(Pending(target).Length == 0, "Recovery left a pending folder");
            });
        }
        Run(root, "scan", (dir, target, data) => {
            File.WriteAllBytes(Path.Combine(dir, "empty"), new byte[0]);
            string readOnly = Path.Combine(dir, "readonly");
            File.WriteAllText(readOnly, "preserve");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            var plan = Engine.Scan(target, CancellationToken.None, delegate { });
            Assert(plan.Files.Count == 1 && plan.Skipped == 2 && plan.Bytes == data.Length, "Incorrect scan");
            MustFail(() => Engine.RequireSpace(target, Int64.MaxValue));
            Assert(File.ReadAllText(readOnly) == "preserve", "Read-only file changed");
        });
    }
    static void Run(string root, string name, Action<string, Target, byte[]> action) {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        byte[] data = new byte[2 * 1024 * 1024 + 37];
        new Random(561).NextBytes(data);
        File.WriteAllBytes(DataPath(dir), data);
        action(dir, new Target(dir, true), data);
        Console.WriteLine("PASS " + name);
    }
    static void MustFail(Action action) {
        try { action(); }
        catch (IOException) { return; }
        throw new Exception("Expected an I/O error");
    }
    static void Check(string file, byte[] expected) {
        byte[] actual = File.ReadAllBytes(file);
        Assert(expected.Length == actual.Length, "Size changed");
        for (int i = 0; i < expected.Length; i++) Assert(expected[i] == actual[i], "Data changed at " + i);
    }
    static string[] Pending(Target target) {
        return Engine.Scan(target, CancellationToken.None, delegate { }).Pending.ToArray();
    }
}
