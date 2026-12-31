using System.Net;
using CIM.Core;
using CIM.Desktop;

namespace CIM.Tests;

public static class MentionTests
{
    public static void Run()
    {
        var self = new string('A', 64);
        var lin = new string('B', 64);
        var offline = new string('C', 64);
        var visitor = new string('D', 64);
        Peer[] online = [new(lin, "小林", IPAddress.Loopback, 1234), new(visitor, "全员", IPAddress.Loopback, 5678)];
        var lobby = MentionChoice.Build(self, "小夏", online, null);
        if (lobby.Count != 3 || lobby[0].Token != "@全员 " ||
            lobby.Single(c => c.Id == visitor).Token != "@全员#DDDDDDDD ")
            throw new Exception("大厅提醒列表或全员保留名处理不正确。");
        var target = lobby.Single(c => c.Matches("林"));
        if (target.Token != "@小林 " || !target.Matches("bbbb") ||
            target.Insertion("早上@好", 3, 3) != (2, "@小林 ") ||
            target.Insertion("CIM", 3, 3) != (3, " @小林 ") ||
            target.Insertion("早上好", 1, 2) != (1, "@小林 "))
            throw new Exception("提醒的昵称搜索、光标或替换位置不正确。");

        var group = new ChatGroup("group", "测试群", self, [
            new(self, "小夏", Relationship.None),
            new(lin, "旧昵称", Relationship.None),
            new(offline, "小林", Relationship.None)]);
        var choices = MentionChoice.Build(self, "小夏", online, group);
        if (choices.Count != 3 || choices[1].Token != "@小林#BBBBBBBB " ||
            choices[2].Token != "@小林#CCCCCCCC " || !choices[2].Detail.Contains("离线"))
            throw new Exception("群内重名、离线成员或在线昵称显示不正确。");

        var spaced = MentionChoice.Build(self, "小夏", [online[0], online[1] with { Name = "小林 同学" }], null);
        if (spaced.Single(c => c.Id == lin).Token != "@小林#BBBBBBBB " ||
            spaced.Single(c => c.Id == visitor).Token != "@小林 同学 ")
            throw new Exception("包含空格的昵称和短昵称未区分。");
    }
}
