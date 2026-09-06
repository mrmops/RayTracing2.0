using System;
using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Threading.Tasks;

namespace RayTracing2._0
{
    public static class Benchmarker
    {
        // Writes CSV lines to Benchmarks/benchmarks.csv in solution root
        public static async Task RunAsync(Size frameSize, int[] tileSizes, int[] rayDepths = null, int iterations = 3, string outputDir = "Benchmarks", int samplesPerPixelAxis = 1)
        {
            Directory.CreateDirectory(outputDir);
            var file = Path.Combine(outputDir, "benchmarks.csv");
            var header = "Timestamp;TileSize;Iteration;ElapsedMs;PixelsPerSec;Width;Height;ProcCount" + Environment.NewLine;
            if (!File.Exists(file)) File.WriteAllText(file, header);

            var telemetryFile = Path.Combine(outputDir, "telemetry.csv");
            var telemetryHeader = "Timestamp;TileSize;Iteration;FrameMs;PixelCount;TraceRayCalls;TraceRayMs;IntersectionMs;ShadingMs;CopyMs;HitCount" + Environment.NewLine;
            if (!File.Exists(telemetryFile)) File.WriteAllText(telemetryFile, telemetryHeader);

            rayDepths ??= new int[] { 4 };

            foreach (var tile in tileSizes)
            {
                foreach (var depth in rayDepths)
                {
                    using var scene = new SceneWrapper();
                    var sceneObj = scene.Scene;
                    sceneObj.TileSize = tile;
                    sceneObj.RayDepth = depth;
                    sceneObj.SamplesPerPixelAxis = samplesPerPixelAxis;

                    using var bmp = new Bitmap(frameSize.Width, frameSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);

                    // Warmup
                    await sceneObj.RenderFrameAsync(frameSize, bmp);

                    for (int i = 0; i < iterations; i++)
                    {
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                        var sw = Stopwatch.StartNew();
                        await sceneObj.RenderFrameAsync(frameSize, bmp);
                        sw.Stop();

                        bmp.Save(Environment.GetEnvironmentVariable("SHOT") ?? "shot.png", System.Drawing.Imaging.ImageFormat.Png);
                        var ms = sw.Elapsed.TotalMilliseconds;
                        var pxPerSec = (frameSize.Width * (double)frameSize.Height) / Math.Max(1e-6, sw.Elapsed.TotalSeconds);

                        var line = string.Join(';', new string[] {
                            DateTime.UtcNow.ToString("O"),
                            tile.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            depth.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ms.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                            pxPerSec.ToString("F0", System.Globalization.CultureInfo.InvariantCulture),
                            frameSize.Width.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            frameSize.Height.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            Environment.ProcessorCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        }) + Environment.NewLine;
                        await File.AppendAllTextAsync(file, line);
                        Console.WriteLine(line.Trim());

                        // collect telemetry from scene
                        var telemetry = sceneObj.CollectAndResetTelemetry(ms, frameSize.Width * frameSize.Height);
                        var tline = string.Join(';', new string[] {
                            telemetry.TimestampUtc.ToString("O"),
                            tile.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            depth.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                            telemetry.FrameMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                            telemetry.PixelCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            telemetry.TraceRayCalls.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            telemetry.TraceRayMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                            telemetry.IntersectionMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                            telemetry.ShadingMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                            telemetry.CopyMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                            telemetry.HitCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        }) + Environment.NewLine;
                        await File.AppendAllTextAsync(telemetryFile, tline);
                        Console.WriteLine(tline.Trim());
                    }
                }
            }
        }

        // Helper wrapper to allow disposal if Scene later holds unmanaged resources
        private sealed class SceneWrapper : IDisposable
        {
            public Scene Scene { get; }
            public SceneWrapper()
            {
                // Benchmarks are the one place worth paying the per-ray timing overhead for.
                Scene = new Scene { EnableTelemetry = true };
            }
            public void Dispose()
            {
                // nothing to dispose now
            }
        }
    }
}
