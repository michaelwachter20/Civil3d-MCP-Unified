// The only place the plugin resolves caller-supplied paths and writes files (tests/security_boundary.test.ts allows
// direct file writes only here and in PluginLog.cs). Serves no JSON-RPC method; every handler that imports, exports,
// opens a drawing or saves a script calls it.
// Rules it enforces: absolute paths only, canonicalized, inside CIVIL3D_IMPORT_ROOTS / CIVIL3D_EXPORT_ROOTS (else
// CIVIL3D_FILE_ROOTS, else the user's Documents folder); per-command extension allowlist; no links or junctions on the
// way; never importing from the suite's shared knowledge folder (SharedFolder.Root, job databases are reference only),
// except a job's User Knowledge folder for reference reads, and never exporting into it (the plugin's own saved
// scripts there go through WriteFileWithinDirectoryAtomic); no overwrite unless overwrite=true; writes go to a hidden
// temp file and are moved into place atomically, with the target folder (and the export directory chain) held open
// against swaps. Short-lived working copies go to the plugin's own %TEMP%\civil3d-mcp folder (WriteTemporaryFile).
// It never touches the drawing.
using System.Text;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Civil3DMcpPlugin;

/// <summary>
/// Authoritative filesystem boundary for caller-supplied import and export paths.
/// Paths are canonicalized, restricted to configured roots, and checked against
/// a command-specific extension allowlist before Civil 3D or System.IO sees them.
/// </summary>
internal static class FileBoundary
{
  private const string SharedRootsVariable = "CIVIL3D_FILE_ROOTS";
  private const string ImportRootsVariable = "CIVIL3D_IMPORT_ROOTS";
  private const string ExportRootsVariable = "CIVIL3D_EXPORT_ROOTS";
  private const uint FileListDirectory = 0x00000001;
  private const uint FileFlagBackupSemantics = 0x02000000;
  private const uint FileFlagOpenReparsePoint = 0x00200000;
  private const int FileAttributeTagInfoClass = 9;

  private static readonly Lazy<string[]> ImportRoots = new(() => LoadRoots(ImportRootsVariable));
  private static readonly Lazy<string[]> ExportRoots = new(() => LoadRoots(ExportRootsVariable));

  /// <summary>A file whose data goes into the drawing (points, surfaces, a drawing opened to edit): never one from the
  /// suite's shared folder, whose job databases are a snapshot for reference only.</summary>
  public static string ResolveImportPath(string rawPath, params string[] allowedExtensions) =>
    ResolveRead(rawPath, userKnowledgeAllowed: false, allowedExtensions);

  /// <summary>
  /// A file only read for reference (a go-by drawing, a template, a title block, a drawing opened read-only): it may be one
  /// of the user's own standards in a job's User Knowledge folder (&lt;shared&gt;\projects\&lt;job&gt;\User Knowledge\), but
  /// nothing else in the shared folder.
  /// </summary>
  public static string ResolveReferencePath(string rawPath, params string[] allowedExtensions) =>
    ResolveRead(rawPath, userKnowledgeAllowed: true, allowedExtensions);

  /// <summary>
  /// Resolves a path to read against the import roots. Throws CIVIL3D.PATH_NOT_ALLOWED inside the shared knowledge
  /// folder (unless a User Knowledge file is allowed) and CIVIL3D.OBJECT_NOT_FOUND when the file doesn't exist, plus
  /// every <see cref="ResolvePath"/> error.
  /// </summary>
  private static string ResolveRead(string rawPath, bool userKnowledgeAllowed, string[] allowedExtensions)
  {
    var path = ResolvePath(rawPath, ImportRoots.Value, "import", allowedExtensions);
    RefuseAliasedPath(path);
    if (IsInSharedKnowledgeFolder(path) && !(userKnowledgeAllowed && IsInUserKnowledge(path)))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.PATH_NOT_ALLOWED",
        $"'{path}' is in the suite's shared knowledge folder (job databases, backups, User Knowledge), which is for reference only " +
        "and never a source for a drawing's data. Ask the user for the current source file in the job folder. (The user's own " +
        "standards in a job's User Knowledge folder can be read as a go-by, template or title block, or opened read-only.)");
    }

    if (!File.Exists(path))
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", $"Import file was not found: {path}");
    }

    return path;
  }

  /// <summary>
  /// A folder the caller names for Civil 3D to work in (a data shortcut project or its working folder): absolute,
  /// canonical, no links or junctions, short names or streams on the way, and inside the export roots when Civil 3D
  /// will write there (<paramref name="forWriting"/>: publishing, making a project), else the import roots. Never the
  /// suite's shared knowledge folder. Checks only; creates nothing. 2026-12-03 review: a data shortcut projectFolder
  /// given as a path went straight to Civil 3D, which then wrote shortcut files wherever it pointed.
  /// </summary>
  public static string ResolveDirectory(string rawPath, bool forWriting)
  {
    var trimmed = rawPath?.Trim().TrimEnd('\\', '/') ?? string.Empty;
    var path = ResolvePath(trimmed, forWriting ? ExportRoots.Value : ImportRoots.Value, forWriting ? "export" : "import", Array.Empty<string>());
    RefuseAliasedPath(path);
    if (IsInSharedKnowledgeFolder(path))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.PATH_NOT_ALLOWED",
        $"'{path}' is in the suite's shared knowledge folder, which is for reference only and never a data shortcut project. Use the job's own data shortcut folder.");
    }

    return path;
  }

  /// <summary>
  /// The canonical path for a file to write, inside the export roots with an allowed extension. Writes nothing.
  /// Throws CIVIL3D.PATH_NOT_ALLOWED inside the suite's shared knowledge folder (the default export root, Documents,
  /// contains it; the plugin's own saved scripts are written there through <see cref="WriteFileWithinDirectoryAtomic"/>,
  /// not through this), CIVIL3D.CONFLICT when the file exists and <paramref name="overwrite"/> is false, plus every
  /// <see cref="ResolvePath"/> error.
  /// </summary>
  public static string ResolveExportPath(
    string rawPath,
    bool overwrite,
    params string[] allowedExtensions)
  {
    var path = ResolvePath(rawPath, ExportRoots.Value, "export", allowedExtensions);
    RefuseAliasedPath(path);
    if (IsInSharedKnowledgeFolder(path))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.PATH_NOT_ALLOWED",
        $"'{path}' is in the suite's shared knowledge folder (job databases, backups, User Knowledge), which the Civil 3D " +
        "tools never write to. Save it in the job folder or another folder the user names.");
    }

    if (File.Exists(path) && !overwrite)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.CONFLICT",
        $"Output file already exists: {path}. Set overwrite=true to replace it explicitly.");
    }

    return path;
  }

  /// <summary>
  /// Refuses an output path whose folder doesn't exist, before Civil 3D is asked to write there (a plot, a Save As, a
  /// sheet set file): it failed with Civil 3D's own error, or partway through (2026-12-04, from LuiccianDev/autocad-mcp's
  /// review). Creates nothing: the user says where a new folder goes. Reads only.
  /// </summary>
  public static void RequireExistingFolder(string path)
  {
    var folder = Path.GetDirectoryName(path);
    if (string.IsNullOrEmpty(folder) || Directory.Exists(folder)) return;
    throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT",
      $"The folder '{folder}' doesn't exist, so nothing was written. Pick an existing folder, or ask the user to create it.");
  }

  /// <summary>
  /// Writes <paramref name="content"/> to a caller-supplied export path: resolved as in
  /// <see cref="ResolveExportPath"/>, missing directories created under the root while the directory chain is locked,
  /// written to a hidden temp file and moved into place. Returns the canonical path. Throws CIVIL3D.CONFLICT (exists,
  /// no overwrite), CIVIL3D.FILE_IO_ERROR (write failed; the temp file is removed), CIVIL3D.INVALID_CONFIGURATION
  /// (export root missing) and the path errors.
  /// </summary>
  public static string WriteAllTextAtomic(
    string rawPath,
    string content,
    Encoding encoding,
    bool overwrite,
    params string[] allowedExtensions)
  {
    var path = ResolveExportPath(rawPath, overwrite, allowedExtensions);
    var directory = Path.GetDirectoryName(path)
      ?? throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", "Output path must include a directory.");
    using var directoryLock = LockExportDirectoryChain(directory);

    var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
    try
    {
      File.WriteAllText(tempPath, content, encoding);
      File.Move(tempPath, path, overwrite);
      return path;
    }
    catch (IOException) when (!overwrite && File.Exists(path))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.CONFLICT",
        $"Output file already exists: {path}. Set overwrite=true to replace it explicitly.");
    }
    catch (JsonRpcDispatchException)
    {
      throw;
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.FILE_IO_ERROR",
        $"Unable to write output file '{path}': {exception.Message}");
    }
    finally
    {
      try
      {
        if (File.Exists(tempPath))
        {
          File.Delete(tempPath);
        }
      }
      catch
      {
        // Preserve the original operation result. Stale temp files use a
        // hidden, collision-resistant name and can be removed later.
      }
    }
  }

  /// <summary>
  /// Writes a file inside a plugin-owned directory (for example the saved-script
  /// library). The file name must be a bare name: separators, traversal, and
  /// reparse-point directories are rejected, and the write is atomic. The directory
  /// is held open (<see cref="LockDirectory"/>) for the whole write, so it can't be
  /// renamed or swapped for a junction, nor can any folder above it, between the
  /// check and the move.
  /// </summary>
  public static string WriteFileWithinDirectoryAtomic(
    string directory,
    string fileName,
    string content,
    bool overwrite)
  {
    var path = ResolveFileWithinDirectory(directory, fileName, createDirectory: true);
    using var directoryLock = LockDirectory(Path.GetDirectoryName(path)!);
    if (File.Exists(path) && !overwrite)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.CONFLICT",
        $"File already exists: {path}. Set overwrite=true to replace it explicitly.");
    }

    var tempPath = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
    try
    {
      File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
      File.Move(tempPath, path, overwrite);
      return path;
    }
    catch (JsonRpcDispatchException)
    {
      throw;
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException("CIVIL3D.FILE_IO_ERROR", $"Unable to write '{path}': {exception.Message}");
    }
    finally
    {
      try
      {
        if (File.Exists(tempPath))
        {
          File.Delete(tempPath);
        }
      }
      catch
      {
        // Best effort cleanup of a hidden temp file.
      }
    }
  }

  /// <summary>
  /// Copies <paramref name="sourcePath"/> (read only, shared with Civil 3D, which may hold the file open) to a
  /// bare-named file inside a plugin-owned <paramref name="directory"/>, never replacing a file that exists: the copy
  /// goes to a hidden temp name first and is moved into place, with the directory held open against swaps. The copy keeps
  /// the source's last-write time, so a later caller can tell whether the source changed since. For WriteSafety's
  /// drawing backups. CIVIL3D.CONFLICT when the target exists, CIVIL3D.FILE_IO_ERROR when the copy fails.
  /// </summary>
  public static string CopyFileIntoDirectoryAtomic(string sourcePath, string directory, string fileName)
  {
    var path = ResolveFileWithinDirectory(directory, fileName, createDirectory: true);
    using var directoryLock = LockDirectory(Path.GetDirectoryName(path)!);
    if (File.Exists(path))
    {
      throw new JsonRpcDispatchException("CIVIL3D.CONFLICT", $"File already exists: {path}.");
    }

    var tempPath = Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
    try
    {
      File.Copy(sourcePath, tempPath, overwrite: false);
      File.SetLastWriteTimeUtc(tempPath, File.GetLastWriteTimeUtc(sourcePath));
      File.Move(tempPath, path, overwrite: false);
      return path;
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException("CIVIL3D.FILE_IO_ERROR", $"Unable to copy '{sourcePath}' to '{path}': {exception.Message}");
    }
    finally
    {
      try
      {
        if (File.Exists(tempPath))
        {
          File.Delete(tempPath);
        }
      }
      catch
      {
        // Best effort cleanup of a hidden temp file.
      }
    }
  }

  /// <summary>Deletes a bare-named file inside a plugin-owned directory.</summary>
  public static bool DeleteFileWithinDirectory(string directory, string fileName)
  {
    var path = ResolveFileWithinDirectory(directory, fileName, createDirectory: false);
    if (!File.Exists(path))
    {
      return false;
    }

    try
    {
      File.Delete(path);
      return true;
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException("CIVIL3D.FILE_IO_ERROR", $"Unable to delete '{path}': {exception.Message}");
    }
  }

  /// <summary>The plugin's own folder for short-lived working copies: %TEMP%\civil3d-mcp. Nothing else is written there.</summary>
  public static string TemporaryDirectory => Path.Combine(Path.GetTempPath(), "civil3d-mcp");

  /// <summary>
  /// Writes <paramref name="content"/> to a new uniquely named file in <see cref="TemporaryDirectory"/> (with
  /// <paramref name="extension"/>, e.g. ".txt", so a program that goes by extension reads it right) and returns its
  /// path. For working copies the plugin hands to Civil 3D, such as a point file in the Windows code page; the caller
  /// removes it with <see cref="DeleteTemporaryFile"/>. CIVIL3D.INVALID_INPUT for an extension that isn't a short
  /// alphanumeric one, CIVIL3D.FILE_IO_ERROR when the write fails.
  /// </summary>
  public static string WriteTemporaryFile(byte[] content, string extension)
  {
    if (extension.Length > 0
        && (extension.Length > 10 || extension[0] != '.' || !extension.Skip(1).All(char.IsAsciiLetterOrDigit)))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{extension}' can't be a temporary file's extension.");
    }

    var path = ResolveFileWithinDirectory(TemporaryDirectory, $"copy-{Guid.NewGuid():N}{extension}", createDirectory: true);
    using var directoryLock = LockDirectory(Path.GetDirectoryName(path)!);
    try
    {
      using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
      stream.Write(content);
      return path;
    }
    catch (Exception exception)
    {
      throw new JsonRpcDispatchException("CIVIL3D.FILE_IO_ERROR", $"Unable to write a temporary copy '{path}': {exception.Message}");
    }
  }

  /// <summary>
  /// A new, not yet existing, uniquely named path in <see cref="TemporaryDirectory"/> (created if needed) for a file that
  /// Civil 3D itself writes, such as the PNG a plot makes (ViewImageCommands); the caller removes it with
  /// <see cref="DeleteTemporaryFile"/>. CIVIL3D.INVALID_INPUT for an extension that isn't a short alphanumeric one.
  /// </summary>
  public static string NewTemporaryPath(string extension)
  {
    if (extension.Length is < 2 or > 10 || extension[0] != '.' || !extension.Skip(1).All(char.IsAsciiLetterOrDigit))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{extension}' can't be a temporary file's extension.");
    }

    return ResolveFileWithinDirectory(TemporaryDirectory, $"copy-{Guid.NewGuid():N}{extension}", createDirectory: true);
  }

  /// <summary>
  /// Removes a file <see cref="WriteTemporaryFile"/> (or a writer given <see cref="NewTemporaryPath"/>) made. Only files directly in <see cref="TemporaryDirectory"/> are
  /// touched (anything else is CIVIL3D.INVALID_INPUT). Best effort: called from <c>finally</c> blocks, so a file that
  /// can't be deleted is logged and left (false) rather than hiding the caller's own error; true when it was deleted.
  /// </summary>
  public static bool DeleteTemporaryFile(string path)
  {
    var fullPath = Path.GetFullPath(path);
    if (!string.Equals(Path.GetDirectoryName(fullPath), Path.GetFullPath(TemporaryDirectory), StringComparison.OrdinalIgnoreCase))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"'{path}' is not one of the plugin's temporary files.");
    }

    try
    {
      return DeleteFileWithinDirectory(TemporaryDirectory, Path.GetFileName(fullPath));
    }
    catch (JsonRpcDispatchException exception) when (exception.Code == "CIVIL3D.FILE_IO_ERROR")
    {
      PluginLog.Warn("FileBoundary", exception.Message);
      return false;
    }
  }

  /// <summary>
  /// Holds <paramref name="directory"/> open until disposed, without following a link (CIVIL3D.PATH_NOT_ALLOWED when it
  /// is one): while held, neither it nor any folder above it can be renamed or replaced, so a path checked once still
  /// leads to the same place when the file is written. Files inside can still be created, replaced and deleted.
  /// CIVIL3D.FILE_IO_ERROR when it can't be opened.
  /// </summary>
  internal static IDisposable LockDirectory(string directory) =>
    new DirectoryChainLock([OpenLockedDirectory(Path.GetFullPath(directory))]);

  /// <summary>
  /// Resolves a bare file name inside <paramref name="directory"/>, rejecting traversal (CIVIL3D.INVALID_INPUT for a
  /// bad name, CIVIL3D.PATH_NOT_ALLOWED for a reparse-point directory or a path that escapes). Creates the directory
  /// when <paramref name="createDirectory"/> is true.
  /// </summary>
  public static string ResolveFileWithinDirectory(string directory, string fileName, bool createDirectory)
  {
    if (string.IsNullOrWhiteSpace(fileName) ||
        fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
        fileName.Contains("..", StringComparison.Ordinal) ||
        !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Invalid file name: '{fileName}'.");
    }

    var root = Path.GetFullPath(directory);
    if (createDirectory)
    {
      Directory.CreateDirectory(root);
    }

    if (Directory.Exists(root) && new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint))
    {
      throw new JsonRpcDispatchException("CIVIL3D.PATH_NOT_ALLOWED", $"Directory '{root}' is a reparse point and cannot be used.");
    }

    var path = Path.GetFullPath(Path.Combine(root, fileName));
    var relative = Path.GetRelativePath(root, path);
    if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
    {
      throw new JsonRpcDispatchException("CIVIL3D.PATH_NOT_ALLOWED", $"'{fileName}' resolves outside '{root}'.");
    }

    return path;
  }

  /// <summary>
  /// Canonicalizes an absolute path and checks it against <paramref name="roots"/>, links on the way and the
  /// extension allowlist (empty = any). Throws CIVIL3D.INVALID_INPUT (empty, relative or invalid path),
  /// CIVIL3D.PATH_NOT_ALLOWED (outside the roots, or through a link/junction), CIVIL3D.FILE_TYPE_NOT_ALLOWED.
  /// </summary>
  private static string ResolvePath(
    string rawPath,
    IReadOnlyCollection<string> roots,
    string operation,
    IReadOnlyCollection<string> allowedExtensions)
  {
    if (string.IsNullOrWhiteSpace(rawPath))
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"A non-empty {operation} path is required.");
    }

    if (!Path.IsPathFullyQualified(rawPath))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_INPUT",
        $"The {operation} path must be absolute: {rawPath}");
    }

    string canonicalPath;
    try
    {
      canonicalPath = Path.GetFullPath(rawPath);
    }
    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
    {
      throw new JsonRpcDispatchException("CIVIL3D.INVALID_INPUT", $"Invalid {operation} path: {exception.Message}");
    }

    var matchedRoot = roots.FirstOrDefault(root => IsWithinRoot(canonicalPath, root));
    if (matchedRoot == null)
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.PATH_NOT_ALLOWED",
        $"The {operation} path is outside the configured roots: {canonicalPath}");
    }

    RejectReparsePointTraversal(canonicalPath, matchedRoot);

    var allowed = allowedExtensions
      .Select(NormalizeExtension)
      .ToHashSet(StringComparer.OrdinalIgnoreCase);
    var extension = Path.GetExtension(canonicalPath);
    if (allowed.Count > 0 && !allowed.Contains(extension))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.FILE_TYPE_NOT_ALLOWED",
        $"Extension '{extension}' is not allowed for this operation. Allowed extensions: {string.Join(", ", allowed.Order())}.");
    }

    return canonicalPath;
  }

  /// <summary>
  /// The roots for an operation: its own variable, else CIVIL3D_FILE_ROOTS (both PATH-separator lists of absolute
  /// folders), else the user's Documents folder. Read once per process (Lazy).
  /// </summary>
  private static string[] LoadRoots(string operationVariable)
  {
    var configured = Environment.GetEnvironmentVariable(operationVariable);
    if (string.IsNullOrWhiteSpace(configured))
    {
      configured = Environment.GetEnvironmentVariable(SharedRootsVariable);
    }

    var roots = SplitRoots(configured).ToList();
    if (roots.Count == 0)
    {
      var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
      if (!string.IsNullOrWhiteSpace(documents))
      {
        roots.Add(documents);
      }
    }

    return roots
      .Select(Path.GetFullPath)
      .Distinct(StringComparer.OrdinalIgnoreCase)
      .ToArray();
  }

  /// <summary>The configured root list split on ';'. CIVIL3D.INVALID_CONFIGURATION for a root that isn't absolute.</summary>
  private static IEnumerable<string> SplitRoots(string? configured)
  {
    if (string.IsNullOrWhiteSpace(configured))
    {
      yield break;
    }

    foreach (var root in configured.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      if (!Path.IsPathFullyQualified(root))
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.INVALID_CONFIGURATION",
          $"Configured filesystem root must be absolute: {root}");
      }

      yield return root;
    }
  }

  /// <summary>
  /// Refuses a path that names a place in a second way the text checks can't see: an 8.3 short name ("PROJEC~1", which
  /// passed the shared-folder check as plain text) or an alternate data stream ("out.csv:hidden"). CIVIL3D.PATH_NOT_ALLOWED.
  /// </summary>
  private static void RefuseAliasedPath(string path)
  {
    var segments = path.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
    var shortName = segments.FirstOrDefault(segment => System.Text.RegularExpressions.Regex.IsMatch(segment, @"~\d"));
    if (shortName != null)
    {
      throw new JsonRpcDispatchException("CIVIL3D.PATH_NOT_ALLOWED",
        $"'{path}' uses a short (8.3) folder or file name ('{shortName}'); give the full long path instead.");
    }

    if (path.IndexOf(':', 2) >= 0)
    {
      throw new JsonRpcDispatchException("CIVIL3D.PATH_NOT_ALLOWED", $"'{path}' names an alternate data stream (a ':' after the drive); give a plain file path.");
    }
  }

  /// <summary>
  /// True when the path is inside the suite's shared folder (SharedFolder.Root): the job databases are a snapshot for
  /// reference, so nothing is imported or opened from there (contract: "Reference only").
  /// </summary>
  private static bool IsInSharedKnowledgeFolder(string path)
  {
    try
    {
      return IsWithinRoot(path, Path.GetFullPath(SharedFolder.Root()));
    }
    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
    {
      return false;
    }
  }

  /// <summary>True when the path is inside a job's User Knowledge folder: &lt;shared&gt;\projects\&lt;job&gt;\User Knowledge\...</summary>
  private static bool IsInUserKnowledge(string path)
  {
    try
    {
      var parts = Path.GetRelativePath(Path.GetFullPath(SharedFolder.Root()), path)
        .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
      return parts.Length > 3
        && string.Equals(parts[0], "projects", StringComparison.OrdinalIgnoreCase)
        && string.Equals(parts[2], "User Knowledge", StringComparison.OrdinalIgnoreCase);
    }
    catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
    {
      return false;
    }
  }

  /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or below it (both canonical).</summary>
  private static bool IsWithinRoot(string path, string root)
  {
    var relative = Path.GetRelativePath(root, path);
    return !Path.IsPathRooted(relative)
      && !string.Equals(relative, "..", StringComparison.Ordinal)
      && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
      && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
  }

  /// <summary>
  /// Walks each existing folder or file from <paramref name="root"/> down to <paramref name="path"/> and refuses any
  /// symbolic link or junction (CIVIL3D.PATH_NOT_ALLOWED); CIVIL3D.FILE_IO_ERROR when attributes can't be read.
  /// </summary>
  private static void RejectReparsePointTraversal(string path, string root)
  {
    var relative = Path.GetRelativePath(root, path);
    if (relative == ".")
    {
      return;
    }

    var current = root;
    foreach (var segment in relative.Split(
      [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
      StringSplitOptions.RemoveEmptyEntries))
    {
      current = Path.Combine(current, segment);
      if (!Directory.Exists(current) && !File.Exists(current))
      {
        break;
      }

      try
      {
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
        {
          throw new JsonRpcDispatchException(
            "CIVIL3D.PATH_NOT_ALLOWED",
            $"Filesystem links and junctions are not allowed in caller-supplied paths: {current}");
        }
      }
      catch (JsonRpcDispatchException)
      {
        throw;
      }
      catch (Exception exception)
      {
        throw new JsonRpcDispatchException(
          "CIVIL3D.FILE_IO_ERROR",
          $"Unable to validate filesystem path '{current}': {exception.Message}");
      }
    }
  }

  private static string NormalizeExtension(string extension) =>
    extension.StartsWith('.') ? extension : $".{extension}";

  /// <summary>
  /// Opens a handle on every folder from the longest matching export root down to <paramref name="directory"/>
  /// (creating missing ones), each refusing links and denying delete sharing, so no folder can be swapped for a
  /// junction until the returned lock is disposed. CIVIL3D.PATH_NOT_ALLOWED / INVALID_CONFIGURATION / FILE_IO_ERROR.
  /// </summary>
  private static DirectoryChainLock LockExportDirectoryChain(string directory)
  {
    var canonicalDirectory = Path.GetFullPath(directory);
    var matchedRoot = ExportRoots.Value
      .Where(root => IsWithinRoot(canonicalDirectory, root))
      .OrderByDescending(root => root.Length)
      .FirstOrDefault()
      ?? throw new JsonRpcDispatchException(
        "CIVIL3D.PATH_NOT_ALLOWED",
        $"The export path is outside the configured roots: {canonicalDirectory}");

    if (!Directory.Exists(matchedRoot))
    {
      throw new JsonRpcDispatchException(
        "CIVIL3D.INVALID_CONFIGURATION",
        $"Configured export root does not exist: {matchedRoot}");
    }

    var handles = new List<SafeFileHandle>();
    try
    {
      var current = Path.GetFullPath(matchedRoot);
      handles.Add(OpenLockedDirectory(current));
      var relative = Path.GetRelativePath(current, canonicalDirectory);
      if (relative != ".")
      {
        foreach (var segment in relative.Split(
          [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
          StringSplitOptions.RemoveEmptyEntries))
        {
          var next = Path.Combine(current, segment);
          if (!Directory.Exists(next))
          {
            // The parent handle excludes FILE_SHARE_DELETE, so it cannot be
            // swapped for a junction between creation and the next handle open.
            Directory.CreateDirectory(next);
          }
          handles.Add(OpenLockedDirectory(next));
          current = next;
        }
      }
      return new DirectoryChainLock(handles);
    }
    catch
    {
      foreach (var handle in handles) handle.Dispose();
      throw;
    }
  }

  /// <summary>
  /// Opens a folder handle without following reparse points (Win32 CreateFileW with backup semantics, read/write
  /// sharing only) and refuses it if it is a link. CIVIL3D.FILE_IO_ERROR when it can't be opened or inspected.
  /// The handle asks for FILE_LIST_DIRECTORY: Windows checks sharing only against handles with data access, so a
  /// handle with no access at all (0) didn't stop the folder itself from being renamed and swapped for a junction
  /// (only the folders above it); with it, the missing delete sharing refuses that rename.
  /// </summary>
  private static SafeFileHandle OpenLockedDirectory(string path)
  {
    var handle = CreateFileW(
      path,
      FileListDirectory,
      FileShare.ReadWrite,
      IntPtr.Zero,
      FileMode.Open,
      FileFlagBackupSemantics | FileFlagOpenReparsePoint,
      IntPtr.Zero);
    if (handle.IsInvalid)
    {
      var error = new Win32Exception(Marshal.GetLastWin32Error());
      handle.Dispose();
      throw new JsonRpcDispatchException(
        "CIVIL3D.FILE_IO_ERROR",
        $"Unable to lock filesystem directory '{path}': {error.Message}");
    }

    if (!GetFileInformationByHandleEx(
      handle,
      FileAttributeTagInfoClass,
      out var information,
      (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
    {
      var error = new Win32Exception(Marshal.GetLastWin32Error());
      handle.Dispose();
      throw new JsonRpcDispatchException(
        "CIVIL3D.FILE_IO_ERROR",
        $"Unable to inspect filesystem directory '{path}': {error.Message}");
    }

    if ((information.FileAttributes & FileAttributes.ReparsePoint) != 0)
    {
      handle.Dispose();
      throw new JsonRpcDispatchException(
        "CIVIL3D.PATH_NOT_ALLOWED",
        $"Filesystem links and junctions are not allowed in caller-supplied paths: {path}");
    }
    return handle;
  }

  /// <summary>The folder handles held by <see cref="LockExportDirectoryChain"/>; disposing closes them innermost first.</summary>
  private sealed class DirectoryChainLock(List<SafeFileHandle> handles) : IDisposable
  {
    public void Dispose()
    {
      for (var index = handles.Count - 1; index >= 0; index--)
        handles[index].Dispose();
    }
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct FileAttributeTagInfo
  {
    public FileAttributes FileAttributes;
    public uint ReparseTag;
  }

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  private static extern SafeFileHandle CreateFileW(
    string fileName,
    uint desiredAccess,
    FileShare shareMode,
    IntPtr securityAttributes,
    FileMode creationDisposition,
    uint flagsAndAttributes,
    IntPtr templateFile);

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool GetFileInformationByHandleEx(
    SafeFileHandle file,
    int fileInformationClass,
    out FileAttributeTagInfo fileInformation,
    uint bufferSize);
}
