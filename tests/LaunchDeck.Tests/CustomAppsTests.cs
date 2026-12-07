using System.IO;
using LaunchDeck.Models;
using LaunchDeck.Services;
using Xunit;

namespace LaunchDeck.Tests;

/// <summary>
/// v3.0.0（需求②）：自定义启动项的路径规范化 / 查重 / 合并 / 持久化契约。
///
/// 这些是"同一路径不会进网格两次"（AC-S5）与"手动项不会被重扫冲掉"（S-B）的判据，
/// 全部在临时目录里跑，不碰 %APPDATA%。
/// </summary>
public class CustomAppsTests : IDisposable
{
    private readonly string _dir;

    public CustomAppsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "yisun-custom-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private string Touch(string name, string content = "stub")
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // ---------------- 规范化 ----------------

    [Theory]
    [InlineData(@"C:\Tools\App.exe", @"c:\tools\app.exe")]
    [InlineData(@"  ""C:\Tools\App.exe""  ", @"c:\tools\app.exe")]
    [InlineData(@"C:\Tools\App.exe\\\", @"c:\tools\app.exe")]
    [InlineData(@"C:\Tools\\App.exe", @"c:\tools\app.exe")]
    public void 规范化抹平大小写引号与多余分隔符(string input, string canonical)
    {
        Assert.Equal(CustomApps.Normalize(canonical), CustomApps.Normalize(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void 空路径规范化为空串(string? input)
    {
        Assert.Equal("", CustomApps.Normalize(input));
    }

    [Fact]
    public void 同一个目标不同写法判定为相同()
    {
        Assert.True(CustomApps.SameTarget(@"C:\Tools\App.exe", @"c:\tools\app.exe"));
        Assert.True(CustomApps.SameTarget(@"C:\Tools\", @"c:\tools"));
        Assert.False(CustomApps.SameTarget(@"C:\Tools\App.exe", @"C:\Tools\Other.exe"));
        // 空目标之间不算相同（否则会把"没有目标"的条目互相判重）
        Assert.False(CustomApps.SameTarget("", ""));
        Assert.False(CustomApps.SameTarget(null, null));
    }

    // ---------------- 白名单 ----------------

    [Fact]
    public void 只接受白名单扩展名且必须真实存在()
    {
        var exe = Touch("ok.exe");
        var lnk = Touch("ok.lnk");
        var url = Touch("ok.url");
        var txt = Touch("no.txt");

        Assert.True(CustomApps.IsAllowedFile(exe));
        Assert.True(CustomApps.IsAllowedFile(lnk));
        Assert.True(CustomApps.IsAllowedFile(url));
        Assert.False(CustomApps.IsAllowedFile(txt));
        Assert.False(CustomApps.IsAllowedFile(Path.Combine(_dir, "ghost.exe")));
        Assert.False(CustomApps.IsAllowedFile(null));
    }

    [Fact]
    public void 文件夹判定与取名()
    {
        var folder = Path.Combine(_dir, "我的工具");
        Directory.CreateDirectory(folder);

        Assert.True(CustomApps.IsFolderPath(folder));
        Assert.True(CustomApps.IsFolderPath(folder + "\\"));
        Assert.False(CustomApps.IsFolderPath(Path.Combine(_dir, "不存在")));

        var item = CustomApps.FromPick(folder, "folder");
        Assert.True(item.IsFolder);
        Assert.Equal("我的工具", item.Name);
        Assert.True(CustomApps.Exists(item));
        Assert.Equal(CustomApps.FolderKind, CustomApps.ToEntry(item).Kind);
    }

    [Fact]
    public void 由快捷方式添加时用快捷方式名做显示名()
    {
        var exe = Touch(@"bin\Real.exe");
        var item = CustomApps.FromPick(exe, "app", Path.Combine(_dir, "我的应用.lnk"));
        Assert.Equal("我的应用", item.Name);
        Assert.Equal(CustomApps.CleanPath(exe), item.Target);
    }

    // ---------------- 合并 ----------------

    [Fact]
    public void 手动项顶替同目标的扫描项且不产生重复()
    {
        var exe = Touch("a.exe");
        var scanned = new List<AppEntry>
        {
            new() { Kind = "win32", Target = exe, Name = "扫描名", Source = ScanSources.StartMenuLabel },
            new() { Kind = "win32", Target = Touch("b.exe"), Name = "B", Source = ScanSources.DesktopLabel }
        };
        var custom = new List<CustomItem> { CustomApps.FromPick(exe, "app", null, "手动名") };

        var merged = CustomApps.Merge(scanned, custom);

        Assert.Equal(2, merged.Count);
        Assert.Single(merged, e => CustomApps.SameTarget(e.Target, exe));
        Assert.Equal("手动名", merged[0].Name);
        Assert.Equal(ScanSources.CustomLabel, merged[0].Source);
    }

    [Fact]
    public void 未命中的手动项追加在末尾()
    {
        var scanned = new List<AppEntry> { new() { Kind = "win32", Target = Touch("a.exe"), Name = "A" } };
        var folder = Path.Combine(_dir, "工具集");
        Directory.CreateDirectory(folder);

        var merged = CustomApps.Merge(scanned, new List<CustomItem> { CustomApps.FromPick(folder, "folder") });

        Assert.Equal(2, merged.Count);
        Assert.Equal(CustomApps.FolderKind, merged[^1].Kind);
    }

    [Fact]
    public void 没有手动项时原样返回扫描结果()
    {
        var scanned = new List<AppEntry> { new() { Kind = "win32", Target = @"C:\a.exe", Name = "A" } };
        var merged = CustomApps.Merge(scanned, new List<CustomItem>());
        // 返回的是新列表（调用方会直接改它做去重），条目本身必须原样带过来
        Assert.Equal(scanned.Count, merged.Count);
        Assert.Same(scanned[0], merged[0]);
    }

    // ---------------- 查重 ----------------

    [Fact]
    public void 查重能命中文件夹成员()
    {
        var exe = @"C:\Tools\App.exe";
        var member = new AppEntry { Kind = "win32", Target = exe, Name = "A" };
        var folder = new AppEntry { Kind = "folder", Target = "", Name = "F" };
        folder.Members = new List<AppEntry> { member, new() { Kind = "win32", Target = @"C:\b.exe", Name = "B" } };

        var hit = CustomApps.FindDuplicate(new List<AppEntry> { folder }, @"c:\tools\app.exe");
        Assert.Same(folder, hit);

        Assert.Null(CustomApps.FindDuplicate(new List<AppEntry> { folder }, @"C:\Tools\Other.exe"));
    }

    [Fact]
    public void 查重忽略空位占位()
    {
        var hole = new AppEntry { Kind = "hole", Target = "", Name = "" };
        Assert.Null(CustomApps.FindDuplicate(new List<AppEntry> { hole }, @"C:\Tools\App.exe"));
    }

    // ---------------- 持久化 ----------------

    [Fact]
    public void 落盘后能原样读回()
    {
        var exe = Touch("a.exe");
        var items = new List<CustomItem> { CustomApps.FromPick(exe, "app") };

        Assert.True(CustomApps.Save(_dir, items));
        var loaded = CustomApps.Load(_dir, out var reset);

        Assert.False(reset);
        Assert.Single(loaded);
        Assert.True(CustomApps.SameTarget(loaded[0].Target, exe));
        Assert.Equal(ScanSources.CustomLabel, loaded[0].Source);
    }

    [Fact]
    public void 存档里已存在的重复目标只保留第一条()
    {
        File.WriteAllText(Path.Combine(_dir, CustomApps.FileName),
            "{\"items\":[{\"target\":\"C:\\\\T\\\\a.exe\",\"name\":\"A\",\"kind\":\"app\"},"
            + "{\"target\":\"c:\\\\t\\\\a.exe\",\"name\":\"A2\",\"kind\":\"app\"}]}");

        var loaded = CustomApps.Load(_dir, out var reset);
        Assert.False(reset);
        Assert.Single(loaded);
        Assert.Equal("A", loaded[0].Name);
    }

    [Fact]
    public void 损坏存档备份为corrupt并按空表运行()
    {
        var path = Path.Combine(_dir, CustomApps.FileName);
        File.WriteAllText(path, "{ not json");

        var loaded = CustomApps.Load(_dir, out var reset);

        Assert.True(reset);
        Assert.Empty(loaded);
        Assert.True(File.Exists(path + ".corrupt"));
    }

    [Fact]
    public void 没有存档文件时按空表运行()
    {
        var loaded = CustomApps.Load(_dir, out var reset);
        Assert.False(reset);
        Assert.Empty(loaded);
    }

    [Fact]
    public void 移除按规范化目标匹配()
    {
        var exe = Touch("a.exe");
        var folder = Path.Combine(_dir, "f");
        Directory.CreateDirectory(folder);

        var items = new List<CustomItem>
        {
            CustomApps.FromPick(exe, "app"),
            CustomApps.FromPick(folder, "folder")
        };

        var left = CustomApps.Remove(items, exe.ToUpperInvariant());
        Assert.Single(left);
        Assert.True(left[0].IsFolder);
        Assert.False(CustomApps.HasCustom(left, exe));
    }

    [Fact]
    public void 保存是原子写不留临时文件()
    {
        var exe = Touch("a.exe");
        Assert.True(CustomApps.Save(_dir, new List<CustomItem> { CustomApps.FromPick(exe, "app") }));
        Assert.False(File.Exists(Path.Combine(_dir, CustomApps.FileName + ".tmp")));
        Assert.True(File.Exists(Path.Combine(_dir, CustomApps.FileName)));
    }
}
