using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

using XEngine.Runtime;

namespace XEngine.Editor.Projects;

/// <summary>
/// Represents a XEngine project on disk.
/// A project is a folder containing an Assets/ directory and a .xengine marker file.
/// </summary>
public class Project
{
    private ProjectDirectoryLease? _directoryLease;
    private ProjectFolderFavorites? _folderFavorites;
    internal ProjectFolderFavorites FolderFavorites => _folderFavorites ??= new(RootPath);
    private ProjectSavedSearches? _savedSearches;
    internal ProjectSavedSearches SavedSearches => _savedSearches ??= new(RootPath);
    public static Project? Current { get; private set; }

    public string Name { get; private set; }
    public string RootPath { get; private set; }
    /// <summary>
    /// Absolute path of the game project's IDE solution, named after the project's "name" field
    /// in &lt;Name&gt;.xengine: &lt;RootPath&gt;/&lt;Name&gt;.slnx (or &lt;Name&gt;.sln if that is
    /// the existing file). Does not scan or guess other solution names.
    /// </summary>
    public string SolutionPath
    {
        get
        {
            string slnx = Path.Combine(RootPath, Name + ".slnx");
            if (File.Exists(slnx)) return slnx;
            string sln = Path.Combine(RootPath, Name + ".sln");
            if (File.Exists(sln)) return sln;
            return slnx;
        }
    }

    // Standard directories
    public string AssetsPath => Path.Combine(RootPath, "Assets");
    public string LibraryPath => Path.Combine(RootPath, "Library");
    public string CachePath => Path.Combine(RootPath, "Library", "cache");
    public string PlatformCachePath => Path.Combine(CachePath, "platforms");
    public string PlatformCacheBlobsPath => Path.Combine(PlatformCachePath, "blobs");
    public string PlatformCacheTargetsPath => Path.Combine(PlatformCachePath, "targets");
    public string ThumbnailsPath => Path.Combine(RootPath, "Library", "thumbnails");
    public string ProjectSettingsPath => Path.Combine(RootPath, "ProjectSettings");
    public string PackagesPath => Path.Combine(RootPath, "Packages");
    public string TempPath => Path.Combine(RootPath, "Temp");
    public string LogsPath => Path.Combine(RootPath, "Logs");
    public string XEngineFilePath => Path.Combine(RootPath, $"{Name}.xengine");
    public string MetadataDbPath => Path.Combine(LibraryPath, "metadata.db");
    public string EditorStatePath => Path.Combine(LibraryPath, "EditorState.json");

    // Build
    public string BuildTempPath => Path.Combine(TempPath, "PlayerBuild");

    // Script compilation
    public string ScriptAssemblyPath => Path.Combine(LibraryPath, "ScriptAssemblies");
    public string GameAssemblyPath => Path.Combine(ScriptAssemblyPath, $"{Name}.Game.dll");
    public string EditorAssemblyPath => Path.Combine(ScriptAssemblyPath, $"{Name}.Editor.dll");
    public string GameCsprojPath => Path.Combine(RootPath, $"{Name}.Game.csproj");
    public string EditorCsprojPath => Path.Combine(RootPath, $"{Name}.Editor.csproj");
    public string AutoSaveScenePath => Path.Combine(LibraryPath, "~autosave.scene");

    private Project(string rootPath, string name)
    {
        RootPath = Path.GetFullPath(rootPath);
        Name = name;
    }

    /// <summary>
    /// Create a new project at the given path.
    /// </summary>
    public static Project Create(string parentFolder, string projectName, bool exclusive = false)
    {
        string rootPath = Path.Combine(parentFolder, projectName);

        if (Directory.Exists(rootPath) && Directory.GetFileSystemEntries(rootPath).Length > 0)
            throw new InvalidOperationException($"Directory '{rootPath}' already exists and is not empty.");

        var project = new Project(rootPath, projectName);
        if (exclusive)
            project._directoryLease = ProjectDirectoryLease.Acquire(rootPath);
        try
        {
            project.EnsureDirectories();
            project.WriteXEngineFile();
            StandardProjectTemplate.Seed(project);

            // Create a default .gitignore
            string gitignore = Path.Combine(rootPath, ".gitignore");
            if (!File.Exists(gitignore))
            {
                File.WriteAllText(gitignore,
                    "Library/\nTemp/\nLogs/\n*.csproj\n*.sln\n*.slnx\n.vs/\nbin/\nobj/\n# MacOS\n.DS_Store\n");
            }

            // Non-destructive MSBuild customization surface. The generated .csproj files are rewritten on
            // every recompile, so this checked-in file is where users add their own references.
            string buildProps = Path.Combine(rootPath, "Directory.Build.props");
            if (!File.Exists(buildProps))
                File.WriteAllText(buildProps, DirectoryBuildPropsTemplate);

            // ★ AI agent harness — seed the agent scaffolding (.mcp.json / AGENTS.md / skills, 三件套)
            // so a fresh project is immediately agent-operable. Best-effort: a missing engine layout
            // (no cli/skills, no harness/) must never block project creation.
            TrySeedHarness(rootPath);

            return project;
        }
        catch
        {
            project._directoryLease?.Dispose();
            throw;
        }
    }

    private static void TrySeedHarness(string rootPath)
    {
        try
        {
            var result = XEngine.Ai.Harness.HarnessInstaller.Install(rootPath);
            if (!result.Success)
            {
                Console.Error.WriteLine($"[xengine] agent harness not seeded: {result.Error}");
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[xengine] agent harness seeding failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Open an existing project from a root folder or .xengine file path.
    /// </summary>
    public static Project Open(string path, bool exclusive = false)
    {
        string rootPath;

        if (File.Exists(path) && path.EndsWith(".xengine", StringComparison.OrdinalIgnoreCase))
        {
            rootPath = Path.GetDirectoryName(path)!;
        }
        else if (Directory.Exists(path))
        {
            rootPath = path;
        }
        else
        {
            throw new DirectoryNotFoundException($"Project path not found: {path}");
        }

        rootPath = Path.GetFullPath(rootPath);

        // Validate it's a project must have Assets/ folder
        string assetsDir = Path.Combine(rootPath, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new InvalidOperationException($"Not a valid XEngine project: missing Assets/ folder in '{rootPath}'");

        // Read the project name from the .xengine file's "name" field; fall back to the folder name.
        string name = Path.GetFileName(rootPath);
        var xengineFiles = Directory.GetFiles(rootPath, "*.xengine");
        if (xengineFiles.Length > 0)
        {
            try
            {
                string json = File.ReadAllText(xengineFiles[0]);
                var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("name", out var nameProp))
                    name = nameProp.GetString() ?? name;
            }
            catch { }
        }

        var project = new Project(rootPath, name);
        if (exclusive)
            project._directoryLease = ProjectDirectoryLease.Acquire(rootPath);
        try
        {
            project.EnsureDirectories();

            // Write .xengine file if missing
            if (xengineFiles.Length == 0)
                project.WriteXEngineFile();

            return project;
        }
        catch
        {
            project._directoryLease?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Ensure the same-named solution exists and incrementally add the given .csproj files to it.
    /// Existing entries (including user-added ones) are preserved; no entries are removed.
    /// When <paramref name="solutionFolder"/> is provided, projects are grouped under that virtual
    /// solution folder (for example "/Build/") without changing their on-disk paths.
    /// </summary>
    public void SyncSolution(IEnumerable<string> csprojPaths, string? solutionFolder = null)
    {
        string solutionPath = SolutionPath;
        try
        {
            bool exists = File.Exists(solutionPath);
            string text = exists ? File.ReadAllText(solutionPath) : "<Solution>\n</Solution>\n";
            string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            bool changed = !exists;

            if (solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                string? folderName = NormalizeSlnxFolderName(solutionFolder);
                foreach (string csproj in csprojPaths)
                {
                    string relative = Path.GetRelativePath(RootPath, csproj).Replace('\\', '/');
                    string needle = $"Path=\"{relative}\"";
                    string entry = folderName == null
                        ? $"  <Project {needle} />"
                        : $"    <Project {needle} />";

                    if (!text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        int insertAt;
                        if (folderName == null)
                        {
                            insertAt = FindSlnxInsertionPoint(text, newline);
                            if (insertAt < 0) continue;
                        }
                        else if (!FindSlnxFolderInsertionPoint(ref text, folderName, newline, out insertAt))
                            continue;
                        text = text.Insert(insertAt, entry + newline);
                        changed = true;
                        continue;
                    }

                    // Already present: if a folder was requested, move root-level entries into it.
                    if (folderName == null) continue;
                    if (IsInsideSlnxFolder(text, folderName, needle)) continue;

                    int lineStart = text.LastIndexOf(newline, text.IndexOf(needle, StringComparison.OrdinalIgnoreCase),
                        StringComparison.Ordinal);
                    lineStart = lineStart < 0 ? 0 : lineStart + newline.Length;
                    int lineEnd = text.IndexOf(newline, lineStart, StringComparison.Ordinal);
                    if (lineEnd < 0) lineEnd = text.Length;
                    else lineEnd += newline.Length;
                    text = text.Remove(lineStart, lineEnd - lineStart);

                    if (FindSlnxFolderInsertionPoint(ref text, folderName, newline, out int folderInsertAt))
                    {
                        text = text.Insert(folderInsertAt, entry + newline);
                        changed = true;
                    }
                }
            }
            else
            {
                // Classic .sln format
                string? folder = string.IsNullOrWhiteSpace(solutionFolder)
                    ? null
                    : solutionFolder.Trim().Trim('/');
                string folderGuid = folder == null ? string.Empty : DeterministicGuid("xengine-sln-folder:" + folder);
                if (folder != null && !text.Contains($"\"{folder}\", \"{folder}\", \"{folderGuid}\"", StringComparison.OrdinalIgnoreCase))
                {
                    const string folderTypeGuid = "{2150E333-8FDC-42A3-9474-1A3956D46DE8}";
                    string folderBlock = $"Project(\"{folderTypeGuid}\") = \"{folder}\", \"{folder}\", \"{folderGuid}\"" + newline
                        + "EndProject" + newline;
                    int global = text.IndexOf("Global", StringComparison.OrdinalIgnoreCase);
                    text = global < 0 ? text + newline + folderBlock : text.Insert(global, folderBlock);
                    changed = true;
                }

                foreach (string csproj in csprojPaths)
                {
                    string winRelative = Path.GetRelativePath(RootPath, csproj).Replace('/', '\\');
                    string guid;
                    int existing = text.IndexOf($"\"{winRelative}\"", StringComparison.OrdinalIgnoreCase);
                    if (existing >= 0)
                    {
                        int lineStart = text.LastIndexOf("Project(", existing, StringComparison.OrdinalIgnoreCase);
                        int lineEnd = text.IndexOf(newline, existing, StringComparison.Ordinal);
                        if (lineStart >= 0 && lineEnd > lineStart)
                        {
                            string header = text[lineStart..lineEnd];
                            int lastComma = header.LastIndexOf(',');
                            if (lastComma >= 0)
                                guid = header[(lastComma + 1)..].Trim().Trim('"');
                            else
                                guid = DeterministicGuid("xengine-sln:" + winRelative);
                        }
                        else guid = DeterministicGuid("xengine-sln:" + winRelative);
                    }
                    else
                    {
                        guid = DeterministicGuid("xengine-sln:" + winRelative);
                        const string projectTypeGuid = "{9A19103F-16F7-4668-BE54-9A1E7A4F7556}";
                        string name = Path.GetFileNameWithoutExtension(csproj);
                        string block = $"Project(\"{projectTypeGuid}\") = \"{name}\", \"{winRelative}\", \"{guid}\"" + newline
                            + "EndProject" + newline;

                        int global = text.IndexOf("Global", StringComparison.OrdinalIgnoreCase);
                        text = global < 0 ? text + newline + block : text.Insert(global, block);

                        const string marker = "GlobalSection(ProjectConfigurationPlatforms) = postSolution";
                        int cfg = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                        if (cfg >= 0)
                        {
                            int insertAt = cfg + marker.Length;
                            int cfgEnd = text.IndexOf(newline, insertAt, StringComparison.Ordinal);
                            if (cfgEnd < 0) cfgEnd = text.Length;
                            var cfgLines = new StringBuilder();
                            foreach (string c in new[] { "Debug", "Release" })
                            {
                                cfgLines.Append(newline)
                                    .Append("\t\t").Append(guid).Append('.').Append(c).Append("|Any CPU.ActiveCfg = ").Append(c).Append("|Any CPU")
                                    .Append(newline)
                                    .Append("\t\t").Append(guid).Append('.').Append(c).Append("|Any CPU.Build.0 = ").Append(c).Append("|Any CPU");
                            }
                            text = text.Insert(cfgEnd, cfgLines.ToString());
                        }
                        changed = true;
                    }

                    if (folder == null) continue;
                    string nesting = $"{guid} = {folderGuid}";
                    if (text.Contains(nesting, StringComparison.OrdinalIgnoreCase)) continue;

                    const string nestMarker = "GlobalSection(NestedProjects) = preSolution";
                    int nest = text.IndexOf(nestMarker, StringComparison.OrdinalIgnoreCase);
                    if (nest >= 0)
                    {
                        int insertAt = nest + nestMarker.Length;
                        int nestEnd = text.IndexOf(newline, insertAt, StringComparison.Ordinal);
                        if (nestEnd < 0) nestEnd = text.Length;
                        text = text.Insert(nestEnd, newline + "\t\t" + nesting);
                    }
                    else
                    {
                        const string globalEnd = "EndGlobal";
                        int end = text.LastIndexOf(globalEnd, StringComparison.OrdinalIgnoreCase);
                        string section = newline + "\t" + nestMarker + newline + "\t\t" + nesting + newline + "\tEndGlobalSection" + newline;
                        text = end < 0 ? text + section : text.Insert(end, section);
                    }
                    changed = true;
                }
            }

            if (changed)
                File.WriteAllText(solutionPath, text);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[Project] Failed to sync solution '{solutionPath}': {ex.Message}");
        }
    }

    private static string DeterministicGuid(string key)
    {
        byte[] guidBytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key))[..16];
        return "{" + new Guid(guidBytes).ToString("D").ToUpperInvariant() + "}";
    }

    private static string? NormalizeSlnxFolderName(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        string trimmed = folder.Trim().Trim('/');
        return trimmed.Length == 0 ? null : "/" + trimmed + "/";
    }

    private static bool IsInsideSlnxFolder(string text, string folderName, string needle)
    {
        string folderDecl = $"<Folder Name=\"{folderName}\"";
        int folderAt = text.IndexOf(folderDecl, StringComparison.OrdinalIgnoreCase);
        if (folderAt < 0) return false;
        int folderClose = text.IndexOf("</Folder>", folderAt, StringComparison.OrdinalIgnoreCase);
        int projectAt = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        return folderClose > folderAt && projectAt > folderAt && projectAt < folderClose;
    }

    /// <summary>Returns the insertion offset before </Solution>, creating the root element if absent.</summary>
    private static int FindSlnxInsertionPoint(string text, string newline)
    {
        int close = text.LastIndexOf("</Solution>", StringComparison.OrdinalIgnoreCase);
        return close < 0 ? -1 : close;
    }

    /// <summary>
    /// Ensures the virtual solution folder exists and returns the offset before its closing tag.
    /// May modify <paramref name="text"/> by declaring the folder; <paramref name="insertAt"/> is
    /// the resulting offset in the updated text.
    /// </summary>
    private static bool FindSlnxFolderInsertionPoint(ref string text, string folderName, string newline, out int insertAt)
    {
        string decl = $"  <Folder Name=\"{folderName}\">";
        int folderAt = text.IndexOf(decl, StringComparison.OrdinalIgnoreCase);
        if (folderAt >= 0)
        {
            int close = text.IndexOf("</Folder>", folderAt, StringComparison.OrdinalIgnoreCase);
            if (close >= 0)
            {
                insertAt = FolderLineStart(text, close, newline);
                return true;
            }
        }

        int solutionClose = text.LastIndexOf("</Solution>", StringComparison.OrdinalIgnoreCase);
        string block = decl + newline + "  </Folder>" + newline;
        if (solutionClose < 0)
        {
            text = "<Solution>" + newline + block + "</Solution>" + newline;
            insertAt = FolderLineStart(text, text.LastIndexOf("</Folder>", StringComparison.OrdinalIgnoreCase), newline);
            return true;
        }
        text = text.Insert(solutionClose, block);
        int createdClose = text.IndexOf("</Folder>", solutionClose, StringComparison.OrdinalIgnoreCase);
        insertAt = FolderLineStart(text, createdClose, newline);
        return insertAt >= 0;
    }

    private static int FolderLineStart(string text, int close, string newline)
    {
        if (close < 0) return -1;
        int lineStart = text.LastIndexOf(newline, close, StringComparison.Ordinal);
        return lineStart < 0 ? 0 : lineStart + newline.Length;
    }

    /// <summary>
    /// Set this project as the currently active project.
    /// </summary>
    /// <param name="addToRecent">
    /// When true (default) the project is added to the user's recent-projects list. Tests and other
    /// non-interactive callers pass false to avoid polluting that list.
    /// </param>
    public void SetActive(bool addToRecent = true)
    {
        // Reopening/switching project instances must reload user settings saved since this
        // instance last owned the editor. All visible browsers resolve the active Project.
        if (!ReferenceEquals(Current, this)) { _folderFavorites = null; _savedSearches = null; }
        Current = this;
        if (addToRecent)
            RecentProjects.AddRecent(RootPath, Name);
        Runtime.Debug.Log($"Opened project: {Name} at {RootPath}");
    }

    /// <summary>
    /// Clears the active project (<see cref="Current"/> becomes null). Used when closing a project
    /// or tearing down a test environment.
    /// </summary>
    public static void CloseCurrent()
    {
        Current?._directoryLease?.Dispose();
        if (Current != null) Current._directoryLease = null;
        Current = null;
    }

    /// <summary>
    /// Check if a directory looks like a valid XEngine project.
    /// </summary>
    public static bool IsValidProject(string path)
    {
        if (!Directory.Exists(path)) return false;
        return Directory.Exists(Path.Combine(path, "Assets"));
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(AssetsPath);
        Directory.CreateDirectory(LibraryPath);
        Directory.CreateDirectory(CachePath);
        Directory.CreateDirectory(ThumbnailsPath);
        Directory.CreateDirectory(ProjectSettingsPath);
        Directory.CreateDirectory(PackagesPath);
        Directory.CreateDirectory(TempPath);
        Directory.CreateDirectory(LogsPath);
        Directory.CreateDirectory(ScriptAssemblyPath);
    }

    private void WriteXEngineFile()
    {
        var data = new
        {
            name = Name,
            engine = "XEngine",
            version = "0.0.1",
            created = DateTime.UtcNow.ToString("o")
        };

        string json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(XEngineFilePath, json);
    }

    private const string DirectoryBuildPropsTemplate =
        """
        <Project>

          <!--
            Directory.Build.props (XEngine user MSBuild customization)

            This is where you add NuGet packages for your game. XEngine regenerates the .csproj files on
            every recompile, but never touches this file, and MSBuild imports it into every generated
            user project automatically (editor script assemblies and the shipped player build). Add
            PackageReference, ProjectReference, analyzers, or any other MSBuild here.

            Packages in the default group below are available to your scripts in the editor AND bundled
            into player builds. To keep a package out of player builds (editor tooling only), put it in
            the editor group, which is scoped to the *.Editor assembly by name.
          -->

          <!-- Available everywhere: editor scripts, runtime scripts, and shipped player builds. -->
          <ItemGroup>
            <!-- <PackageReference Include="Newtonsoft.Json" Version="13.0.3" /> -->
            <!-- <ProjectReference Include="..\Shared\Shared.csproj" /> -->
          </ItemGroup>

          <!-- Editor only: never shipped in a player build. -->
          <ItemGroup Condition="$(MSBuildProjectName.EndsWith('.Editor'))">
            <!-- <PackageReference Include="ImGui.NET" Version="1.91.6.1" /> -->
          </ItemGroup>

        </Project>
        """;
}
