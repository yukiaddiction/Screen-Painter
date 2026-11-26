using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Screen_Painter.Services;

/// <summary>
/// Filesystem seam so <see cref="JsonFileRepository"/>'s read-failure policy can be tested off-device:
/// telling "not JSON" apart from "could not be read" (BUG-12) can't be provoked on a real filesystem.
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
