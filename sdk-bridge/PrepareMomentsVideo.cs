using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

internal static class PrepareMomentsVideo
{
    private static readonly Type StorageFile = WinType("Windows.Storage.StorageFile", "Windows.Storage");
    private static readonly Type FileProperties = WinType("Windows.Storage.FileProperties.StorageItemContentProperties", "Windows.Storage");
    private static readonly Type VideoProperties = WinType("Windows.Storage.FileProperties.VideoProperties", "Windows.Storage");
    private static readonly Type Transcoder = WinType("Windows.Media.Transcoding.MediaTranscoder", "Windows.Media.Transcoding");
    private static readonly Type Prepared = WinType("Windows.Media.Transcoding.PrepareTranscodeResult", "Windows.Media.Transcoding");
    private static readonly Type EncodingProfile = WinType("Windows.Media.MediaProperties.MediaEncodingProfile", "Windows.Media.MediaProperties");
    private static readonly Type VideoEncoding = WinType("Windows.Media.MediaProperties.VideoEncodingProperties", "Windows.Media.MediaProperties");
    private static readonly Type Quality = WinType("Windows.Media.MediaProperties.VideoEncodingQuality", "Windows.Media.MediaProperties");

    private static Type WinType(string name, string assembly)
    {
        return Type.GetType(name + ", " + assembly + ", ContentType=WindowsRuntime", true);
    }

    private static Task AsyncTask(object operation, Type result, string interfaceName)
    {
        var method = typeof(System.WindowsRuntimeSystemExtensions).GetMethods().Single(candidate =>
            candidate.Name == "AsTask" && candidate.IsGenericMethodDefinition && candidate.GetParameters().Length == 1 &&
            candidate.GetParameters()[0].ParameterType.Name == interfaceName);
        var task = (Task)method.MakeGenericMethod(result).Invoke(null, new[] { operation });
        task.GetAwaiter().GetResult();
        return task;
    }

    private static object WaitFor(object operation, Type result)
    {
        var task = AsyncTask(operation, result, "IAsyncOperation`1");
        return task.GetType().GetProperty("Result").GetValue(task, null);
    }

    private static object GetVideoProperties(object file)
    {
        var properties = StorageFile.GetProperty("Properties").GetValue(file, null);
        return WaitFor(FileProperties.GetMethod("GetVideoPropertiesAsync").Invoke(properties, null), VideoProperties);
    }

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length != 2 || !File.Exists(args[0]) || !File.Exists(args[1]) ||
                new FileInfo(args[1]).Length != 0 || String.Equals(args[0], args[1], StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Invalid source or destination.");

            var open = StorageFile.GetMethod("GetFileFromPathAsync");
            var source = WaitFor(open.Invoke(null, new object[] { args[0] }), StorageFile);
            var properties = GetVideoProperties(source);
            var duration = (TimeSpan)VideoProperties.GetProperty("Duration").GetValue(properties, null);
            var width = (uint)VideoProperties.GetProperty("Width").GetValue(properties, null);
            var height = (uint)VideoProperties.GetProperty("Height").GetValue(properties, null);
            if (duration <= TimeSpan.Zero || width < 2 || height < 2)
                throw new InvalidOperationException("The original video could not be read.");
            if (duration.TotalSeconds <= 30)
            {
                Console.WriteLine("original");
                return 0;
            }

            var destination = WaitFor(open.Invoke(null, new object[] { args[1] }), StorageFile);
            var profile = EncodingProfile.GetMethod("CreateMp4").Invoke(null, new[] { Enum.Parse(Quality, "HD720p") });
            var video = EncodingProfile.GetProperty("Video").GetValue(profile, null);
            VideoEncoding.GetProperty("Width").SetValue(video, width - width % 2, null);
            VideoEncoding.GetProperty("Height").SetValue(video, height - height % 2, null);
            var bitrate = (uint)VideoProperties.GetProperty("Bitrate").GetValue(properties, null);
            if (bitrate > 0) VideoEncoding.GetProperty("Bitrate").SetValue(video, bitrate, null);
            var transcoder = Activator.CreateInstance(Transcoder);
            Transcoder.GetProperty("AlwaysReencode").SetValue(transcoder, true, null);
            Transcoder.GetProperty("TrimStartTime").SetValue(transcoder, TimeSpan.Zero, null);
            foreach (var seconds in new[] { 30.0, 29.9 })
            {
                Transcoder.GetProperty("TrimStopTime").SetValue(transcoder, TimeSpan.FromSeconds(seconds), null);
                var ready = WaitFor(Transcoder.GetMethod("PrepareFileTranscodeAsync").Invoke(transcoder,
                    new[] { source, destination, profile }), Prepared);
                if (!(bool)Prepared.GetProperty("CanTranscode").GetValue(ready, null))
                    throw new InvalidOperationException("Windows could not transcode this video.");
                AsyncTask(Prepared.GetMethod("TranscodeAsync").Invoke(ready, null), typeof(double), "IAsyncActionWithProgress`1");
                var actual = (TimeSpan)VideoProperties.GetProperty("Duration").GetValue(GetVideoProperties(destination), null);
                if (actual.TotalSeconds > 0 && actual.TotalSeconds <= 30)
                {
                    Console.WriteLine("trimmed");
                    return 0;
                }
            }
            throw new InvalidOperationException("The output video duration could not be verified.");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetBaseException().Message);
            return 1;
        }
    }
}
