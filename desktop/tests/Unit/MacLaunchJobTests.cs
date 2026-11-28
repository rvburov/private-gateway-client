using System.Xml.Linq;
using PrivateGateway.Client.Core.Platform;

namespace PrivateGateway.Client.Tests.Unit;

public sealed class MacLaunchJobTests
{
    [Fact]
    public void A_one_shot_job_starts_explicitly_and_preserves_arguments_without_xml_injection()
    {
        string[] arguments = ["/bin/sh", "/a path/with & <symbols>/script", "</string><key>UserName</key><string>root", ""];
        var document = XDocument.Parse(MacLaunchJob.Plist("test<&>job", arguments, "/a path/install.log"));
        var elements = document.Root!.Element("dict")!.Elements().ToArray();
        var values = Enumerable.Range(0, elements.Length / 2).ToDictionary(index => elements[index * 2].Value, index => elements[index * 2 + 1]);

        values["Label"].Value.ShouldBe("test<&>job");
        values["ProgramArguments"].Elements("string").Select(value => value.Value).ShouldBe(arguments);
        values["RunAtLoad"].Name.LocalName.ShouldBe("true");
        values["KeepAlive"].Name.LocalName.ShouldBe("false");
        values.ShouldNotContainKey("UserName");
        values["AssociatedBundleIdentifiers"].Element("string")!.Value.ShouldBe(MacAppIdentity.BundleIdentifier);
    }
}
