using ViberAttendance.Core.Configuration;
using ViberAttendance.Core.Sheets;

namespace ViberAttendance.Tests;

public sealed class CustomNumberIdentityTests
{
    [Fact]
    public void SameNameWithDifferentIdentitiesKeepsBothNumbers()
    {
        var index = CustomNumberDirectory.Index(
        [
            new CustomNumber { Name = "张三", Code = "18", Identity = "aaa" },
            new CustomNumber { Name = "张三", Code = "27", Identity = "bbb" },
            new CustomNumber { Name = "张三", Code = "9" }
        ]);

        Assert.Equal("18", CustomNumberDirectory.Find(index, "张三", "aaa"));
        Assert.Equal("27", CustomNumberDirectory.Find(index, "后来改名", "bbb"));
        Assert.Equal("9", CustomNumberDirectory.Find(index, "张 三"));
        Assert.Equal("9", CustomNumberDirectory.Find(index, "张三", "没有这号"));
        Assert.Equal(string.Empty, CustomNumberDirectory.Find(index, "李四", "ccc"));
    }

    [Fact]
    public void IdentityAloneMatchesAndSelfIsExact()
    {
        var stored = CustomNumberDirectory.Normalize(
        [
            new CustomNumber { Name = "", Code = "9", Identity = " abc " },
            new CustomNumber { Name = "安娜", Code = "1", Identity = "self" },
            new CustomNumber { Name = "安娜", Code = "2", Identity = "Self" },
            new CustomNumber { Name = "安娜", Code = "3" }
        ]);
        var index = CustomNumberDirectory.Index(stored);

        Assert.Equal("9", CustomNumberDirectory.Find(index, "", "abc"));
        Assert.Equal("9", CustomNumberDirectory.Find(index, "别的名字", "abc"));
        Assert.Equal("1", CustomNumberDirectory.Find(index, "别人", "self"));
        Assert.Equal("2", CustomNumberDirectory.Find(index, "安娜", "Self"));
        Assert.Equal("3", CustomNumberDirectory.Find(index, "安娜", "SELF"));
        Assert.Equal("3", CustomNumberDirectory.Find(index, "安 娜"));
        Assert.Contains(stored, item => item.Identity == "self" && item.Code == "1");
        Assert.Contains(stored, item => item.Identity == "Self" && item.Code == "2");
    }

    [Fact]
    public void DuplicateIdentityKeepsTheLastCodeAndNameOnlyRowsStillMerge()
    {
        var stored = CustomNumberDirectory.Merge(
            [new CustomNumber { Name = "张三", Code = "旧" }, new CustomNumber { Name = "张三", Code = "18", Identity = "aaa" }],
            [new CustomNumber { Name = "张 三", Code = "新" }, new CustomNumber { Name = "李四", Code = "27", Identity = "aaa" }]);

        Assert.Equal(2, stored.Count);
        Assert.Contains(stored, item => item.Identity.Length == 0 && item.Code == "新");
        Assert.Contains(stored, item => item.Identity == "aaa" && item.Code == "27" && item.Name == "李四");
    }

    [Fact]
    public void ClipboardAcceptsTwoColumnsAndThreeColumns()
    {
        var pasted = CustomNumberDirectory.Parse(
            "姓名\t号码\t内部编号\r\n张 三\t18\r\n李四,27\r\n王五  36\r\n,8,only-id\r\n赵六\t19\tbbb");
        var index = CustomNumberDirectory.Index(pasted);

        Assert.Equal("18", CustomNumberDirectory.Find(index, "张三"));
        Assert.Equal("27", CustomNumberDirectory.Find(index, "李 四"));
        Assert.Equal("36", CustomNumberDirectory.Find(index, "王五"));
        Assert.Equal("8", CustomNumberDirectory.Find(index, "", "only-id"));
        Assert.Equal("19", CustomNumberDirectory.Find(index, "别人", "bbb"));
        Assert.Equal(string.Empty, CustomNumberDirectory.Find(index, "没有的人"));
    }

    [Fact]
    public void InvisibleMarksAndMissingIdentityStillFindTheNumber()
    {
        var index = CustomNumberDirectory.Index(
        [
            new CustomNumber { Name = "Anna", Code = "18" },
            new CustomNumber { Name = "张三", Code = "27", Identity = "aaa" },
            new CustomNumber { Name = "李四", Code = "5", Identity = "bbb" },
            new CustomNumber { Name = "李四", Code = "6", Identity = "ccc" }
        ]);

        Assert.Equal("18", CustomNumberDirectory.Find(index, "\u2068Anna\u2069"));
        Assert.Equal("18", CustomNumberDirectory.Find(index, "Ａｎｎａ\u200B"));
        Assert.Equal("27", CustomNumberDirectory.Find(index, "张三"));
        Assert.Equal(string.Empty, CustomNumberDirectory.Find(index, "张三", "zzz"));
        Assert.Equal(string.Empty, CustomNumberDirectory.Find(index, "李四"));
    }

    [Fact]
    public void OpenSheetUsesOnlyARebuiltGoogleAddress()
    {
        Assert.True(ViberAttendance.App.Services.LinkSheetProtocol.TryGetOpenAddress(
            "https://docs.google.com/spreadsheets/d/FAKE_id-123/edit#gid=0", out var address));
        Assert.Equal("https://docs.google.com/spreadsheets/d/FAKE_id-123/edit", address);
        Assert.False(ViberAttendance.App.Services.LinkSheetProtocol.TryGetOpenAddress("file:///C:/Windows/notepad.exe", out _));
        Assert.False(ViberAttendance.App.Services.LinkSheetProtocol.TryGetOpenAddress("", out _));
    }

    [Fact]
    public void AnAmbiguousNameDoesNotPickOnePersonsNumber()
    {
        var index = CustomNumberDirectory.Index(
        [
            new CustomNumber { Name = "张三", Code = "18", Identity = "aaa" },
            new CustomNumber { Name = "张三", Code = "27", Identity = "bbb" },
            new CustomNumber { Name = "李四", Code = "5" }
        ]);

        Assert.False(index.TryMatchNameRow("张三", out _));
        Assert.True(index.TryMatchNameRow("李四", out var code));
        Assert.Equal("5", code);
        Assert.True(index.TryMatchNameRow("没有", out var missing));
        Assert.Equal(string.Empty, missing);
    }
}
