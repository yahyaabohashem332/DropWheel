using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Petal.App.Shell;

/// <summary>
/// How an AI assistant (Claude and others that speak the Model Context Protocol) is told to use DropWheel's tools:
/// it runs "petal mcp", the command line program beside DropWheel, and talks to it on its input and output.
/// </summary>
public static class AssistantSetup
{
    /// <summary>
    /// The program the assistant runs, by its full path (the "petal" command is on PATH only if the installer was
    /// asked): Petal.com in DropWheel's folder, or in the Store's package its "petal.exe" alias, which Windows keeps
    /// in WindowsApps; a build that wasn't published has petal-cli.exe.
    /// </summary>
    public static string Command(bool packaged, string appFolder, string localAppData)
    {
        if (packaged)
            return Path.Combine(localAppData, "Microsoft", "WindowsApps", "petal.exe");
        var com = Path.Combine(appFolder, "Petal.com");
        var dev = Path.Combine(appFolder, "petal-cli.exe");
        return !File.Exists(com) && File.Exists(dev) ? dev : com;
    }

    public static string Command() => Command(Packaged.IsPackaged, AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>The lines for Claude Desktop's claude_desktop_config.json, which Cursor and others read the same way.</summary>
    public static string Json(string command) => new JsonObject
    {
        ["mcpServers"] = new JsonObject
        {
            ["dropwheel"] = new JsonObject { ["command"] = command, ["args"] = new JsonArray("mcp") },
        },
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    /// <summary>
    /// The lines for VS Code's own mcp.json (the user's, from MCP: Open User Configuration, or a workspace's
    /// .vscode\mcp.json), which names its servers under "servers" with their type.
    /// </summary>
    public static string VsCode(string command) => new JsonObject
    {
        ["servers"] = new JsonObject
        {
            ["dropwheel"] = new JsonObject { ["type"] = "stdio", ["command"] = command, ["args"] = new JsonArray("mcp") },
        },
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    /// <summary>The command that adds DropWheel to Claude Code for every project of this user, typed in a terminal.</summary>
    public static string ClaudeCode(string command) => $"claude mcp add --scope user dropwheel -- \"{command}\" mcp";
}
