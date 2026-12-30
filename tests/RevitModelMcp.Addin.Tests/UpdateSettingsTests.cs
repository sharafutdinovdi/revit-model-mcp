using System.Reflection;
using System.Text;
using Nice3point.TUnit.Revit;

namespace RevitModelMcp.Addin.Tests;

public sealed class UpdateSettingsTests : RevitApiUiTest
{
    // Windows PowerShell and Notepad save UTF-8 with a byte order mark. The reader of .NET Framework in Revit 2022-2024 refuses it.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UpdateSettingsAreReadWithAndWithoutByteOrderMarkAsync(bool byteOrderMark)
    {
        var path = Path.Combine(Path.GetTempPath(), $"rmm-update-settings-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"updateMode":"notify","updateCheck":false}""", new UTF8Encoding(byteOrderMark));
        try
        {
            // The reader and its types stay private; reflection avoids changing the shipped API for tests.
            var service = typeof(RevitModelMcp.Application).Assembly.GetType("RevitModelMcp.Updates.UpdateService", true)!;
            var type = service.GetNestedType("UpdateSettings", BindingFlags.NonPublic)!;
            var settings = service.GetMethod("ReadJson", BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(type).Invoke(null, new object[] { path });
            await Assert.That(type.GetProperty("UpdateMode")!.GetValue(settings)).IsEqualTo((object)"notify");
            await Assert.That(type.GetProperty("UpdateCheck")!.GetValue(settings)).IsEqualTo((object)false);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
