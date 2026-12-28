using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChikaiSharp.Models;

namespace ChikaiSharp.Services;

internal static class ProfileStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    internal static ProfileData Load(string file)
    {
        if (!File.Exists(file))
            return new ProfileData();

        using var stream = File.Open(
            file,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        var data = JsonSerializer.Deserialize<ProfileData>(stream, Options)
            ?? throw new JsonException("配置文件为空。");
        data.Validate();
        return data;
    }

    private static void Save(string file, ProfileData value)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
        Directory.CreateDirectory(directory);
        string temp = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            using (var stream = new FileStream(
                temp,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, Options);
                stream.Flush(true);
            }
            File.Move(temp, file, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal static void Update(string file, Action<ProfileData> change)
    {
        using var mutex = new Mutex(false, @"Local\ChikaiSharp.Profiles");
        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException)
        {
            // The previous writer exited; reload the last complete file.
        }
        try
        {
            var data = Load(file);
            change(data);
            data.Validate();
            Save(file, data);
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }
}
