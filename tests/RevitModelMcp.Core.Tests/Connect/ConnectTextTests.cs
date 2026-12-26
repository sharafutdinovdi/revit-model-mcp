using System.Reflection;
using RevitModelMcp.Connect;

namespace RevitModelMcp.Core.Tests.Connect;

public sealed class ConnectTextTests
{
    [Test]
    public async Task WindowTextHasNoLongDashes()
    {
        var texts = typeof(ConnectText).GetFields(BindingFlags.Public | BindingFlags.Static).Select(field => (string)field.GetValue(null)!)
            .Append(ConnectText.OtherApps(2)).ToList();
        await Assert.That(texts).IsNotEmpty();
        await Assert.That(texts.Where(text => text.Contains('\u2014') || text.Contains('\u2013'))).IsEmpty();
    }
}
