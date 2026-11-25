using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Screen_Painter.Services;

/// <summary>
/// The handful of filesystem operations the JSON repositories need.
///
/// <para>
/// Exists so the read-failure policy in <see cref="JsonFileRepository"/> can be exercised off-device:
/// the difference between "the file is not JSON" and "the file could not be read" is the whole of
/// BUG-12, and it is not observable through a device filesystem alone.
/// </para>
/// </summary>
public interface IFileStore
{
    bool Exists(string path);

    Task<string> ReadAllTextAsync(string path);

    Task WriteAllTextAsync(string path, string contents);

    void Move(string source, string destination, bool overwrite);

    void Replace(string source, string destination, string? backup);

    IEnumerable<string> ListFiles(string directory, string searchPattern);

    void Delete(string path);
}

/// <summary>The real filesystem.</summary>
public sealed class SystemFileStore : IFileStore
{
    public static SystemFileStore Instance { get; } = new();

    public bool Exists(string path) => File.Exists(path);

    public Task<string> ReadAllTextAsync(string path) => File.ReadAllTextAsync(path);

    public Task WriteAllTextAsync(string path, string contents) => File.WriteAllTextAsync(path, contents);

    public void Move(string source, string destination, bool overwrite) => File.Move(source, destination, overwrite);

    public void Replace(string source, string destination, string? backup) => File.Replace(source, destination, backup);

    public IEnumerable<string> ListFiles(string directory, string searchPattern)
        => Directory.EnumerateFiles(directory, searchPattern);

    public void Delete(string path) => File.Delete(path);
}
