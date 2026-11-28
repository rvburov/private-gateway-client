using System.Xml.Linq;

namespace PrivateGateway.Client.Core.Platform;

/// <summary>Одноразовое задание launchd: аргументы как данные, явный запуск и связь с пакетом приложения.</summary>
public static class MacLaunchJob
{
    public static string Plist(string label, IReadOnlyList<string> arguments, string? log = null)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(arguments);
        var dictionary = new XElement("dict",
            new XElement("key", "Label"), new XElement("string", label),
            new XElement("key", "AssociatedBundleIdentifiers"), new XElement("array", new XElement("string", MacAppIdentity.BundleIdentifier)),
            new XElement("key", "ProgramArguments"), new XElement("array", arguments.Select(argument => new XElement("string", argument))),
            new XElement("key", "RunAtLoad"), new XElement("true"),
            new XElement("key", "KeepAlive"), new XElement("false"));
        if (log is not null)
        {
            dictionary.Add(new XElement("key", "StandardOutPath"), new XElement("string", log),
                new XElement("key", "StandardErrorPath"), new XElement("string", log));
        }
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + new XElement("plist", new XAttribute("version", "1.0"), dictionary);
    }
}
