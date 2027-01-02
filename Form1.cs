using System;
using System.Drawing;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Windows.Forms;
using RayTracing2._0.SceneObjects.Objects;
using Silk.NET.Vulkan;
using Timer = System.Windows.Forms.Timer;

namespace RayTracing2._0;

public partial class Form1 : Form
{
    private readonly Timer _timer = new() { Interval = 1 };
    private readonly Scene _scene = new();
    protected override bool DoubleBuffered { get; set; } = true;
    private int _angleY;
    private int _angleX;
    private bool _navigate;

    public Form1()
    {
        InitializeComponent();
        _vulkanPanel.KeyDown += NavigateCamera;
        _vulkanPanel.MouseMove += RotateCamera;
        _vulkanPanel.MouseClick += ToggleIsNavigation;
        // Панель рендера занимает всё окно и в z-order лежит выше метки — вытаскиваем метку наверх.
        label1.BringToFront();
        Size = new Size(600, 600);

        // On shown: import models from output 3dobj/friren folder (if present) on background thread, then start render thread
        Shown += async (_, __) =>
        {
            
            try
            {
                var baseDir = AppContext.BaseDirectory;
                var modelDir = System.IO.Path.Combine(baseDir, "3dobj", Utils.ModelImporter.DefaultModelDirectory);
                if (System.IO.Directory.Exists(modelDir))
                {
                    var files = new List<string>();
                    files.AddRange(System.IO.Directory.EnumerateFiles(modelDir, "*.glb"));
                    files.AddRange(System.IO.Directory.EnumerateFiles(modelDir, "*.gltf"));
                    await Task.Run(() =>
                    {
                        foreach (var f in files)
                        {
                            Console.WriteLine($"Loading model: {f}");
                            _scene.LoadModel(f);
                        }
                    });
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Model load error: {ex.Message}");
            }


            _scene.DumpStats();

            // Сцена выгружается на GPU один раз; дальше каждый кадр уходит только камера.
            _vulkanPanel.SetScene(_scene.ExportGpuScene());
            new Thread(RenderGpuLoop) { IsBackground = true }.Start();
        };
    }

    private void RenderGpuLoop()
    {
        var frames = 0;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            try
            {
                _vulkanPanel.RenderFrame(_scene.CameraPosition, _scene.RotationMatrix, _scene.SamplesPerPixelAxis);

                // Метка статуса обновляется раз в 30 кадров: каждый кадр — слишком частый
                // Invoke для UI-потока.
                if (++frames % 30 == 0 && IsHandleCreated)
                {
                    var fps = frames / stopwatch.Elapsed.TotalSeconds;
                    BeginInvoke((Action)(() => label1.Text = $"{CameraStatus()} | GPU {fps:F0} fps"));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Vulkan render error: {ex.Message}");
                Thread.Sleep(500);
            }
        }
    }

    public async void UpdateFrame()
    {
        Size currentSize = new Size(pictureBox.Width, pictureBox.Height);

        Bitmap frontBuffer = new Bitmap(currentSize.Width, currentSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        Bitmap backBuffer = new Bitmap(currentSize.Width, currentSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);

        // Set initial image
        pictureBox.Invoke(new MyDelegate(UpdateImage), frontBuffer);

        while (true)
        {
            // Check for resize
            var newSize = new Size(pictureBox.Width, pictureBox.Height);
            if (newSize.Width <= 0 || newSize.Height <= 0)
            {
                await Task.Delay(50);
                continue;
            }

            if (newSize != currentSize)
            {
                // recreate buffers on resize
                var oldFront = frontBuffer;
                var oldBack = backBuffer;

                var newFront = new Bitmap(newSize.Width, newSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                var newBack = new Bitmap(newSize.Width, newSize.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);

                frontBuffer = newFront;
                backBuffer = newBack;
                currentSize = newSize;

                // set the pictureBox to use the new front buffer before disposing old ones
                pictureBox.Invoke(new MyDelegate(UpdateImage), frontBuffer);

                // now dispose old buffers
                try { oldFront.Dispose(); } catch { }
                try { oldBack.Dispose(); } catch { }
            }

            // Render into backBuffer
            var rendered = await _scene.RenderFrameAsync(currentSize, backBuffer);

            // perform swap of local references
            var tmp = frontBuffer;
            frontBuffer = backBuffer;
            backBuffer = tmp;

            // Swap image on UI thread to show the newly rendered frontBuffer
            pictureBox.Invoke((Action)(() =>
            {
                pictureBox.Image = frontBuffer;
                pictureBox.Invalidate();

                // The accumulated frame count is what says whether the image on screen is still
                // converging, so it has to be updated every frame rather than on a key press.
                label1.Text = CameraStatus();
            }));

            // small yield to UI thread
            await Task.Yield();
        }
    }

    public delegate void MyDelegate(Bitmap bitmap);

    private void UpdateImage(Bitmap bitmap)
    {
        try
        {
            pictureBox.Image = bitmap;
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
            Console.ReadLine();
            throw;
        }
    }

    private void ToggleIsNavigation(object? sender, MouseEventArgs e)
    {
        _navigate = !_navigate;
        if (_navigate)
        {
            Point leftTop = _vulkanPanel.PointToScreen(new Point(_vulkanPanel.Width / 2, _vulkanPanel.Height / 2));
            Cursor.Position = leftTop;
            Cursor.Hide();
        }
        else
        {
            Cursor.Show();
        }
    }

    private void RotateCamera(object? sender, MouseEventArgs e)
    {
        if (!_navigate)
        {
            return;
        }

        var d = Math.PI / 180;

        var pictureBoxWidthCenter = _vulkanPanel.Width / 2;
        var pictureBoxHeightCenter = _vulkanPanel.Height / 2;

        _angleY += e.X - pictureBoxWidthCenter;
        _angleX += e.Y - pictureBoxHeightCenter;

        var rotationMatrix = Matrix4x4.Multiply(
            Matrix4x4.CreateRotationX((float)(_angleX * d)),
            Matrix4x4.CreateRotationY((float)(_angleY * d))

        );


        _scene.RotationMatrix = rotationMatrix;


        Point leftTop = _vulkanPanel.PointToScreen(new Point(pictureBoxWidthCenter, pictureBoxHeightCenter));
        Cursor.Position = leftTop;
    }

    private void pictureBox_Click(object sender, EventArgs e) => pictureBox.Focus();

    private string CameraStatus() =>
        $"Camera Position: {_scene.CameraPosition.X:F2}, {_scene.CameraPosition.Y:F2}, {_scene.CameraPosition.Z:F2}"
        + $" | SSAA {_scene.SamplesPerPixelAxis}x{_scene.SamplesPerPixelAxis}"
        + $" | frames {_scene.AccumulatedFrames}";

    private void NavigateCamera(object? sender, KeyEventArgs e)
    {
        switch (e.KeyCode)
        {
            // Supersampling costs the square of the grid size, so it is worth being able to
            // drop back to 1 to move the camera and turn it up again once the shot is framed.
            case Keys.D1:
            case Keys.D2:
            case Keys.D3:
            case Keys.D4:
                {
                    _scene.SamplesPerPixelAxis = e.KeyCode - Keys.D0;
                    break;
                }
            case Keys.E:
                {
                    MeshObject.ShowEdges = !MeshObject.ShowEdges;
                    break;
                }
        }

        if (!_navigate)
            return;

        var d = 0.02f;
        var camera = _scene.CameraPosition;
        switch (e.KeyCode)
        {
            case Keys.A:
                {
                    _scene.CameraPosition = Vector3.Transform(new Vector3(-d, 0, 0), _scene.RotationMatrix) + camera;
                    break;
                }
            case Keys.D:
                {
                    _scene.CameraPosition = Vector3.Transform(new Vector3(d, 0, 0), _scene.RotationMatrix) + camera;
                    break;
                }
            case Keys.W:
                {
                    _scene.CameraPosition = Vector3.Transform(new Vector3(0, 0, d), _scene.RotationMatrix) + camera;
                    break;
                }
            case Keys.S:
                {
                    _scene.CameraPosition = Vector3.Transform(new Vector3(0, 0, -d), _scene.RotationMatrix) + camera;
                    break;
                }

            case Keys.Space:
                {
                    _scene.CameraPosition = new Vector3(0, d, 0) + camera;
                    break;
                }

            case Keys.ShiftKey:
                {
                    _scene.CameraPosition = new Vector3(0, -d, 0) + camera;
                    break;
                }
        }

        label1.Text = CameraStatus();
        label1.Invalidate();
    }

    private void label1_Click(object sender, EventArgs e)
    {

    }
}