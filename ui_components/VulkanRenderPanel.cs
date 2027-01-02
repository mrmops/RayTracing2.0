using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using RayTracing2._0.Infostructure;
using RayTracing2._0.SceneObjects.Objects;
using Silk.NET.Core.Native;
using Silk.NET.Shaderc;

namespace RayTracing2._0.ui_components;

using System;
using System.Windows.Forms;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;
using Buffer = Silk.NET.Vulkan.Buffer;
using ImageLayout = Silk.NET.Vulkan.ImageLayout;

// Панель рендерит кадр целиком на GPU: compute-шейдер (shaders/shader.comp) пишет пиксели
// в storage image, который затем копируется в картинку swapchain и показывается на экране.
// Графического конвейера (render pass, framebuffer, вершинные шейдеры) здесь нет и не нужно.
//
// Схема кадра в RenderFrame:
//   acquire swapchain image
//   -> dispatch compute-шейдера (storage image в layout General)
//   -> barrier: запись шейдера завершена, можно читать
//   -> vkCmdBlitImage: storage image -> swapchain image (с масштабом, если холст меньше)
//   -> barrier: swapchain image в PresentSrc
//   -> submit (ждёт семафор acquire, сигналит семафор + fence)
//   -> present (ждёт семафор submit)
//
// Одновременно в полёте только один кадр (fence ждётся перед записью команд), поэтому
// семафоров и командных буферов по одному — проще и для этой задачи достаточно.
public unsafe class VulkanRenderPanel : Panel
{
    private const int WorkGroupSize = 8;
    private const Format StorageImageFormat = Format.R8G8B8A8Unorm;

    // Инфраструктура Vulkan
    private Vk _vk = null!;
    private Instance _instance;
    private PhysicalDevice _physicalDevice;
    private Device _device;
    private readonly Shaderc _shaderC = Shaderc.GetApi();

    private SurfaceKHR _surface;
    private Queue _graphicsQueue;
    private uint _queueFamilyIndex;

    // Расширения
    private KhrSurface _surfaceExt = null!;
    private KhrWin32Surface _win32SurfaceExt = null!;
    private KhrSwapchain _swapchainExt = null!;

    // Swapchain (image views не нужны: compute пишет в свою картинку, а в swapchain копирует)
    private SwapchainKHR _swapchain;
    private Image[] _swapchainImages = Array.Empty<Image>();
    private Format _swapchainFormat;
    private Extent2D _swapchainExtent;

    // Storage image — «холст», в который compute-шейдер пишет цвета пикселей
    private Image _storageImage;
    private DeviceMemory _storageImageMemory;
    private ImageView _storageImageView;

    // Динамическое разрешение: пока камера/параметры меняются, холст рендерится с
    // пониженным масштабом (быстрый превью-ответ), на месте — полный размер и
    // накопление. В swapchain картинка масштабируется блитом.
    private const float PreviewRenderScale = 0.5f;
    private Extent2D _renderExtent;
    private float _renderScale = 1f;
    private Filter _blitFilter = Filter.Linear;

    // Accumulation image — float-буфер сумм кадров для прогрессивного сглаживания
    // (пока камера стоит, кадры усредняются; см. accumulatedCount в GpuCamera)
    private Image _accumImage;
    private DeviceMemory _accumImageMemory;
    private ImageView _accumImageView;

    // Состояние накопления кадров: сбрасывается при любом изменении картинки —
    // камера, сетка сэмплов, параметры AO/теней или перевыгрузка сцены.
    private int _accumulatedCount;
    private int _frameSeed;
    private Vector3 _lastCameraPosition;
    private Matrix4x4 _lastRotation;
    private int _lastSamplesPerAxis;
    private int _lastAoSamples;
    private float _lastAoRadius;
    private int _lastShadowSamples;
    private int _sceneVersion;
    // -1: первый же кадр гарантированно считается «изменившимся» — свежий
    // accumulation-буфер никогда не читается до первой записи.
    private int _lastSceneVersion = -1;
    private float _lastEdgeWidth;
    private Vector3 _lastEdgeColor;
    private float _lastExposure;
    private float _lastAmbientIntensity;

    // Compute-конвейер
    private DescriptorSetLayout _descriptorSetLayout;
    private DescriptorPool _descriptorPool;
    private DescriptorSet _descriptorSet;
    private PipelineLayout _pipelineLayout;
    private Pipeline _computePipeline;

    // UBO камеры — единственный буфер, обновляемый каждый кадр: host-visible и перманентно
    // отображён в память CPU.
    private Buffer _cameraBuffer;
    private DeviceMemory _cameraBufferMemory;
    private void* _cameraMapped;

    // Буферы сцены. Сцена статична между вызовами SetScene, поэтому они device-local:
    // данные попадают в них одной копией из staging-буфера при выгрузке.
    private Buffer _sphereBuffer;
    private DeviceMemory _sphereBufferMemory;
    private Buffer _triangleBuffer;
    private DeviceMemory _triangleBufferMemory;
    private Buffer _nodeBuffer;
    private DeviceMemory _nodeBufferMemory;
    // Бокс квантования границ узлов BVH (binding 9): два vec4 — min/max.
    private Buffer _sceneBoundsBuffer;
    private DeviceMemory _sceneBoundsBufferMemory;
    private Buffer _materialBuffer;
    private DeviceMemory _materialBufferMemory;
    private Buffer _lightBuffer;
    private DeviceMemory _lightBufferMemory;
    private int _sphereCount;
    private int _triangleCount;
    private int _lightCount;
    private GpuSceneData? _pendingScene;

    // Текстуры. Все они привязаны одним массивом sampler2D (binding 6) — размер обязан
    // совпадать с MaxTextures в shaders/shader.comp. Последняя в _textureViews — фолбэк
    // 1x1, им заполняются незанятые слоты массива.
    private const int MaxTextures = 64;
    private readonly List<Image> _textureImages = new();
    private readonly List<DeviceMemory> _textureMemories = new();
    private readonly List<ImageView> _textureViews = new();
    private Sampler _sampler;

    // Команды и синхронизация
    private CommandPool _commandPool;
    private CommandBuffer _commandBuffer;
    private Semaphore _imageAvailableSemaphore;
    // renderFinished — по семафору на КАЖДУЮ картинку swapchain. Один общий семафор —
    // гонка: QueuePresent ждёт его асинхронно, презенты копятся в очереди (FIFO), а
    // следующий кадр после фенса пере-сигналит тот же бинарный семафор, пока прошлый
    // презент его ещё ждёт — UB по спецификации, на практике редкие белые кадры.
    // Семафор картинки переиспользуется только после её повторного acquire, то есть
    // после гарантированного завершения прошлого презента этой картинки.
    private Semaphore[] _renderFinishedSemaphores = Array.Empty<Semaphore>();
    private Fence _inFlightFence;

    // RenderFrame крутится на фоновом потоке, а OnResize/Dispose приходят из UI-потока.
    private readonly object _renderLock = new();
    private bool _initialized;

    public VulkanRenderPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque, true);
        // Панель должна уметь получать фокус, иначе KeyDown до неё не доходит.
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_initialized) return;

        try
        {
            InitVulkan();
            InitSwapchain();
            InitCompute();
            _initialized = true;
        }
        catch (Exception ex)
        {
            // Console, а не только MessageBox: при запуске из терминала/IDE так текст ошибки
            // (включая сообщение компилятора шейдеров) остаётся в выводе.
            Console.WriteLine($"Ошибка инициализации Vulkan: {ex}");
            MessageBox.Show($"Не удалось инициализировать Vulkan: {ex.Message}");
        }
    }

    private void InitVulkan()
    {
        _vk = Vk.GetApi();

        // 1. Instance. В Debug-сборке включаем validation layers, если установлен Vulkan SDK:
        // без них ошибки Vulkan — это просто чёрный экран без единого сообщения.
        string[] instanceExtensions = { "VK_KHR_surface", "VK_KHR_win32_surface" };
        string[] layers = Array.Empty<string>();

#if DEBUG
        uint layerCount = 0;
        _vk.EnumerateInstanceLayerProperties(ref layerCount, null);
        var availableLayers = new LayerProperties[layerCount];
        fixed (LayerProperties* pLayers = availableLayers)
        {
            _vk.EnumerateInstanceLayerProperties(ref layerCount, pLayers);
            for (int i = 0; i < (int)layerCount; i++)
            {
                var name = Marshal.PtrToStringAnsi((IntPtr)pLayers[i].LayerName);
                if (name == "VK_LAYER_KHRONOS_validation")
                {
                    layers = new[] { name };
                    break;
                }
            }
        }
#endif

        byte** ppExtensions = (byte**)SilkMarshal.StringArrayToPtr(instanceExtensions);
        byte** ppLayers = layers.Length > 0 ? (byte**)SilkMarshal.StringArrayToPtr(layers) : null;

        // ApiVersion обязателен: без него instance создаётся как Vulkan 1.0, и запрос фич
        // Vulkan 1.2 (descriptor indexing для текстур) молча возвращает нули.
        var appName = (byte*)SilkMarshal.StringToPtr("RayTracing2.0");
        var appInfo = new ApplicationInfo
        {
            SType = StructureType.ApplicationInfo,
            PApplicationName = appName,
            ApiVersion = Vk.Version12
        };

        var createInfo = new InstanceCreateInfo
        {
            SType = StructureType.InstanceCreateInfo,
            PApplicationInfo = &appInfo,
            EnabledExtensionCount = (uint)instanceExtensions.Length,
            PpEnabledExtensionNames = ppExtensions,
            EnabledLayerCount = (uint)layers.Length,
            PpEnabledLayerNames = ppLayers
        };
        ThrowIfFailed(_vk.CreateInstance(in createInfo, null, out _instance), "создать Vulkan Instance");
        SilkMarshal.Free((IntPtr)ppExtensions);
        SilkMarshal.Free((IntPtr)appName);
        if (ppLayers != null) SilkMarshal.Free((IntPtr)ppLayers);

        // 2. Surface поверх WinForms-хэндла панели
        if (!_vk.TryGetInstanceExtension(_instance, out _surfaceExt))
        {
            throw new Exception("Расширение VK_KHR_surface не найдено.");
        }

        if (!_vk.TryGetInstanceExtension(_instance, out _win32SurfaceExt))
        {
            throw new Exception("Расширение VK_KHR_win32_surface не найдено.");
        }

        var surfaceCreateInfo = new Win32SurfaceCreateInfoKHR
        {
            SType = StructureType.Win32SurfaceCreateInfoKhr,
            Hinstance = System.Diagnostics.Process.GetCurrentProcess().Handle,
            Hwnd = Handle
        };
        ThrowIfFailed(
            _win32SurfaceExt.CreateWin32Surface(_instance, in surfaceCreateInfo, null, out _surface),
            "создать Surface");

        // 3. Physical Device: перебираем все и берём лучший по классу (дискретка >
        // встройка > остальное). Первый в списке на машинах с двумя GPU часто
        // оказывается встройкой — и весь рейтрейсинг молча шёл на ней.
        uint deviceCount = 0;
        _vk.EnumeratePhysicalDevices(_instance, ref deviceCount, null);
        PhysicalDevice[] devices = new PhysicalDevice[deviceCount];
        fixed (PhysicalDevice* pDevices = devices)
        {
            _vk.EnumeratePhysicalDevices(_instance, ref deviceCount, pDevices);
        }

        if (deviceCount == 0)
        {
            throw new Exception("GPU с поддержкой Vulkan не найден.");
        }

        static int DeviceScore(PhysicalDeviceType type) => type switch
        {
            PhysicalDeviceType.DiscreteGpu => 100,
            PhysicalDeviceType.IntegratedGpu => 10,
            PhysicalDeviceType.VirtualGpu => 5,
            _ => 1
        };

        var bestScore = -1;
        var bestQueueFamily = 0u;
        var bestDeviceName = "";
        var bestDeviceType = PhysicalDeviceType.Other;
        foreach (var device in devices)
        {
            _vk.GetPhysicalDeviceProperties(device, out var props);
            // Descriptor indexing (текстуры) требует Vulkan 1.2 — отсекаем сразу.
            if (props.ApiVersion < Vk.Version12) continue;

            // Семейство очередей, умеющее одновременно graphics, compute и present.
            uint queueFamilyCount = 0;
            _vk.GetPhysicalDeviceQueueFamilyProperties(device, ref queueFamilyCount, null);
            QueueFamilyProperties[] queueFamilies = new QueueFamilyProperties[queueFamilyCount];
            fixed (QueueFamilyProperties* pQueueFamilies = queueFamilies)
            {
                _vk.GetPhysicalDeviceQueueFamilyProperties(device, ref queueFamilyCount, pQueueFamilies);
            }

            uint queueFamily = 0;
            var queueFamilyFound = false;
            for (uint i = 0; i < queueFamilyCount; i++)
            {
                _surfaceExt.GetPhysicalDeviceSurfaceSupport(device, i, _surface, out var support);
                var flags = queueFamilies[i].QueueFlags;
                if (flags.HasFlag(QueueFlags.GraphicsBit) && flags.HasFlag(QueueFlags.ComputeBit) && support)
                {
                    queueFamily = i;
                    queueFamilyFound = true;
                    break;
                }
            }

            if (!queueFamilyFound) continue;

            var score = DeviceScore(props.DeviceType);
            if (score > bestScore)
            {
                bestScore = score;
                _physicalDevice = device;
                bestQueueFamily = queueFamily;
                bestDeviceType = props.DeviceType;
                unsafe
                {
                    bestDeviceName = Marshal.PtrToStringUTF8((IntPtr)props.DeviceName) ?? "";
                }
            }
        }

        if (bestScore < 0)
        {
            throw new Exception("Не найден GPU с Vulkan 1.2 и семейством очередей graphics + compute + present.");
        }

        _queueFamilyIndex = bestQueueFamily;
        Console.WriteLine($"Vulkan device: {bestDeviceName} ({bestDeviceType})");

        // 5. Логический Device с расширением Swapchain.
        // Для текстур нужна индексация массива sampler2D неоднородным индексом (у соседних
        // пикселей разные материалы) — фича descriptor indexing из Vulkan 1.2.
        _vk.GetPhysicalDeviceProperties(_physicalDevice, out var deviceProps);
        if (deviceProps.ApiVersion < Vk.Version12)
        {
            throw new Exception("Нужен Vulkan 1.2 или новее (descriptor indexing для текстур).");
        }

        var supportedFeatures = new PhysicalDeviceVulkan12Features
        {
            SType = StructureType.PhysicalDeviceVulkan12Features
        };
        var features2 = new PhysicalDeviceFeatures2
        {
            SType = StructureType.PhysicalDeviceFeatures2,
            PNext = &supportedFeatures
        };
        _vk.GetPhysicalDeviceFeatures2(_physicalDevice, &features2);
        if (supportedFeatures.ShaderSampledImageArrayNonUniformIndexing.Value == 0)
        {
            throw new Exception("GPU не поддерживает shaderSampledImageArrayNonUniformIndexing.");
        }

        var deviceFeatures = new PhysicalDeviceVulkan12Features
        {
            SType = StructureType.PhysicalDeviceVulkan12Features,
            ShaderSampledImageArrayNonUniformIndexing = true
        };

        float queuePriority = 1.0f;
        var queueCreateInfo = new DeviceQueueCreateInfo
        {
            SType = StructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = _queueFamilyIndex,
            QueueCount = 1,
            PQueuePriorities = &queuePriority
        };

        string[] deviceExtensions = { KhrSwapchain.ExtensionName };
        byte** pDeviceExtensions = (byte**)SilkMarshal.StringArrayToPtr(deviceExtensions);

        var deviceCreateInfo = new DeviceCreateInfo
        {
            SType = StructureType.DeviceCreateInfo,
            QueueCreateInfoCount = 1,
            PQueueCreateInfos = &queueCreateInfo,
            EnabledExtensionCount = (uint)deviceExtensions.Length,
            PpEnabledExtensionNames = pDeviceExtensions,
            PNext = &deviceFeatures
        };

        ThrowIfFailed(_vk.CreateDevice(_physicalDevice, in deviceCreateInfo, null, out _device),
            "создать логический Device");
        SilkMarshal.Free((IntPtr)pDeviceExtensions);

        _vk.GetDeviceQueue(_device, _queueFamilyIndex, 0, out _graphicsQueue);

        _vk.TryGetDeviceExtension(_instance, _device, out _swapchainExt);
    }

    private void InitSwapchain()
    {
        _surfaceExt.GetPhysicalDeviceSurfaceCapabilities(_physicalDevice, _surface, out var capabilities);

        uint width = capabilities.CurrentExtent.Width == uint.MaxValue ? (uint)Width : capabilities.CurrentExtent.Width;
        uint height = capabilities.CurrentExtent.Height == uint.MaxValue ? (uint)Height : capabilities.CurrentExtent.Height;

        if (width == 0 || height == 0)
        {
            // Окно свёрнуто: swapchain не создаём, RenderFrame будет ничего не делать,
            // а OnResize при восстановлении окна вызовет RecreateSwapchain.
            _swapchainExtent = new Extent2D { Width = 0, Height = 0 };
            return;
        }

        _swapchainExtent = new Extent2D { Width = width, Height = height };

        // В эти картинки мы копируем результат compute, поэтому нужен TransferDst.
        // Возможности поверхности это гарантируют далеко не всегда, так что проверяем.
        var usage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferDstBit;
        if ((capabilities.SupportedUsageFlags & ImageUsageFlags.TransferDstBit) == 0)
        {
            throw new Exception("Swapchain на этом GPU не поддерживает TransferDst — копировать результат compute некуда.");
        }

        // Выбираем формат из реально поддерживаемых поверхностью, с предпочтением BGRA8.
        uint formatCount = 0;
        _surfaceExt.GetPhysicalDeviceSurfaceFormats(_physicalDevice, _surface, ref formatCount, null);
        var formats = new SurfaceFormatKHR[formatCount];
        fixed (SurfaceFormatKHR* pFormats = formats)
        {
            _surfaceExt.GetPhysicalDeviceSurfaceFormats(_physicalDevice, _surface, ref formatCount, pFormats);
        }

        var surfaceFormat = formats[0];
        foreach (var f in formats)
        {
            if (f.Format == Format.B8G8R8A8Unorm && f.ColorSpace == ColorSpaceKHR.ColorspaceSrgbNonlinearKhr)
            {
                surfaceFormat = f;
                break;
            }
        }

        _swapchainFormat = surfaceFormat.Format;

        uint imageCount = capabilities.MinImageCount + 1;
        if (capabilities.MaxImageCount > 0 && imageCount > capabilities.MaxImageCount)
        {
            imageCount = capabilities.MaxImageCount;
        }

        var swapchainCreateInfo = new SwapchainCreateInfoKHR
        {
            SType = StructureType.SwapchainCreateInfoKhr,
            Surface = _surface,
            MinImageCount = imageCount,
            ImageFormat = _swapchainFormat,
            ImageColorSpace = surfaceFormat.ColorSpace,
            ImageExtent = _swapchainExtent,
            ImageArrayLayers = 1,
            ImageUsage = usage,
            ImageSharingMode = SharingMode.Exclusive,
            PreTransform = capabilities.CurrentTransform,
            CompositeAlpha = CompositeAlphaFlagsKHR.OpaqueBitKhr,
            PresentMode = PresentModeKHR.FifoKhr,
            Clipped = true,
            OldSwapchain = default
        };

        ThrowIfFailed(_swapchainExt.CreateSwapchain(_device, in swapchainCreateInfo, null, out _swapchain),
            "создать Swapchain");

        uint actualImageCount = 0;
        _swapchainExt.GetSwapchainImages(_device, _swapchain, ref actualImageCount, null);
        _swapchainImages = new Image[actualImageCount];
        fixed (Image* pImages = _swapchainImages)
        {
            _swapchainExt.GetSwapchainImages(_device, _swapchain, ref actualImageCount, pImages);
        }
    }

    // Всё, что нужно compute-конвейеру поверх device и swapchain.
    private void InitCompute()
    {
        CreateStorageImage();
        CreateCameraBuffer();
        CreateCommandsAndSync();
        CreateSampler();

        // Compute-шейдер работает с картинками в layout General. Переводим один раз при
        // создании (и при пересоздании) — дальше они живут в General постоянно, а
        // vkCmdBlitImage умеет читать из General напрямую.
        TransitionStorageImageLayout(_storageImage,
            ImageLayout.Undefined, ImageLayout.General,
            0, AccessFlags.ShaderWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ComputeShaderBit);
        TransitionStorageImageLayout(_accumImage,
            ImageLayout.Undefined, ImageLayout.General,
            0, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ComputeShaderBit);

        // Сцена могла прийти из SetScene до создания Vulkan-хэндла — тогда она ждёт
        // в _pendingScene. Пустая сцена тоже выгружается: дескрипторам нужны валидные
        // буферы в любом случае.
        UploadScene(_pendingScene ?? new GpuSceneData());
        _pendingScene = null;

        CreateDescriptors();
        CreateComputePipeline();
    }

    private void CreateStorageImage()
    {
        _vk.GetPhysicalDeviceFormatProperties(_physicalDevice, StorageImageFormat, out var formatProps);
        var requiredFeatures = FormatFeatureFlags.StorageImageBit | FormatFeatureFlags.BlitSrcBit;
        if ((formatProps.OptimalTilingFeatures & requiredFeatures) != requiredFeatures)
        {
            throw new Exception("GPU does not support RGBA8 storage images with blit source usage.");
        }

        _vk.GetPhysicalDeviceFormatProperties(_physicalDevice, _swapchainFormat, out var swapchainProps);
        if ((swapchainProps.OptimalTilingFeatures & FormatFeatureFlags.BlitDstBit) == 0)
        {
            throw new Exception("Swapchain format does not support blit destination usage.");
        }

        // Линейный фильтр для блита, если формат умеет; иначе ближайший сосед.
        _blitFilter = (formatProps.OptimalTilingFeatures & FormatFeatureFlags.SampledImageFilterLinearBit) != 0
            ? Filter.Linear
            : Filter.Nearest;

        // Размер холста — масштабированный swapchain (динамическое разрешение).
        _renderExtent = new Extent2D(
            Math.Max(1, (uint)(_swapchainExtent.Width * _renderScale)),
            Math.Max(1, (uint)(_swapchainExtent.Height * _renderScale)));

        CreateImage2D(StorageImageFormat, ImageUsageFlags.StorageBit | ImageUsageFlags.TransferSrcBit,
            out _storageImage, out _storageImageMemory, out _storageImageView);

        // Буфер накопления: суммы линейного HDR-цвета, поэтому rgba32f и только Storage —
        // на экран попадает уже усреднённый и тон-мапнутый результат из _storageImage.
        CreateImage2D(Format.R32G32B32A32Sfloat, ImageUsageFlags.StorageBit,
            out _accumImage, out _accumImageMemory, out _accumImageView);
    }

    // Пересоздание холста под новый масштаб рендера. GPU уже idle (RenderFrame держит
    // фенс прошлого кадра), поэтому образы можно удалять прямо здесь.
    private void RecreateRenderImages(float scale)
    {
        DestroyStorageImage();
        _renderScale = scale;
        CreateStorageImage();
        TransitionStorageImageLayout(_storageImage,
            ImageLayout.Undefined, ImageLayout.General,
            0, AccessFlags.ShaderWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ComputeShaderBit);
        TransitionStorageImageLayout(_accumImage,
            ImageLayout.Undefined, ImageLayout.General,
            0, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ComputeShaderBit);
        UpdateDescriptors();
        // Свежий accumulation-буфер содержит мусор (см. RecreateSwapchain).
        _accumulatedCount = 0;
    }

    private void CreateImage2D(Format format, ImageUsageFlags usage,
        out Image image, out DeviceMemory memory, out ImageView view)
    {
        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = format,
            Extent = new Extent3D(_renderExtent.Width, _renderExtent.Height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        ThrowIfFailed(_vk.CreateImage(_device, in imageInfo, null, out image), "создать storage image");

        _vk.GetImageMemoryRequirements(_device, image, out var memReqs);
        var allocInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = memReqs.Size,
            MemoryTypeIndex = FindMemoryType(memReqs.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        ThrowIfFailed(_vk.AllocateMemory(_device, in allocInfo, null, out memory),
            "выделить память storage image");
        ThrowIfFailed(_vk.BindImageMemory(_device, image, memory, 0),
            "привязать память storage image");

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = ImageViewType.Type2D,
            Format = format,
            SubresourceRange = new ImageSubresourceRange
            {
                AspectMask = ImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = 1
            }
        };
        ThrowIfFailed(_vk.CreateImageView(_device, in viewInfo, null, out view),
            "создать ImageView storage image");
    }

    private void CreateCameraBuffer()
    {
        // UBO камеры обновляется с CPU каждый кадр, поэтому host-visible + coherent +
        // перманентный MapMemory вместо staging-буферов.
        CreateBuffer((ulong)sizeof(GpuCamera), BufferUsageFlags.UniformBufferBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
            out _cameraBuffer, out _cameraBufferMemory);
        void* cameraData;
        ThrowIfFailed(_vk.MapMemory(_device, _cameraBufferMemory, 0, (ulong)sizeof(GpuCamera), 0, &cameraData),
            "отобразить память камеры");
        _cameraMapped = cameraData;
    }

    private void CreateDescriptors()
    {
        const int bindingCount = 10;
        var bindings = stackalloc DescriptorSetLayoutBinding[bindingCount];
        for (uint i = 0; i < bindingCount; i++)
        {
            bindings[i] = new DescriptorSetLayoutBinding
            {
                Binding = i,
                DescriptorCount = 1,
                StageFlags = ShaderStageFlags.ComputeBit,
                // 0 и 8 — storage image (холст и буфер накопления), 1 — UBO камеры,
                // 2..5, 7 и 9 — SSBO сцены, 6 — текстуры
                DescriptorType = i == 0 || i == 8 ? DescriptorType.StorageImage
                    : i == 1 ? DescriptorType.UniformBuffer
                    : i == 6 ? DescriptorType.CombinedImageSampler
                    : DescriptorType.StorageBuffer
            };
        }
        bindings[6].DescriptorCount = MaxTextures;

        var layoutInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = bindingCount,
            PBindings = bindings
        };
        ThrowIfFailed(_vk.CreateDescriptorSetLayout(_device, in layoutInfo, null, out _descriptorSetLayout),
            "создать DescriptorSetLayout");

        var poolSizes = stackalloc DescriptorPoolSize[4];
        poolSizes[0] = new DescriptorPoolSize { Type = DescriptorType.StorageImage, DescriptorCount = 2 };
        poolSizes[1] = new DescriptorPoolSize { Type = DescriptorType.UniformBuffer, DescriptorCount = 1 };
        poolSizes[2] = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 6 };
        poolSizes[3] = new DescriptorPoolSize { Type = DescriptorType.CombinedImageSampler, DescriptorCount = MaxTextures };

        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 1,
            PoolSizeCount = 4,
            PPoolSizes = poolSizes
        };
        ThrowIfFailed(_vk.CreateDescriptorPool(_device, in poolInfo, null, out _descriptorPool),
            "создать DescriptorPool");

        var setLayout = _descriptorSetLayout;
        var allocInfo = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _descriptorPool,
            DescriptorSetCount = 1,
            PSetLayouts = &setLayout
        };
        ThrowIfFailed(_vk.AllocateDescriptorSets(_device, in allocInfo, out _descriptorSet),
            "выделить DescriptorSet");

        UpdateDescriptors();
    }

    // Привязывает ресурсы к дескрипторам. Вызывается заново после пересоздания storage image
    // (ресайз окна) и после SetScene (буферы сцены пересоздаются).
    private void UpdateDescriptors()
    {
        var imageInfo = new DescriptorImageInfo
        {
            Sampler = default,
            ImageView = _storageImageView,
            ImageLayout = ImageLayout.General
        };
        var accumImageInfo = new DescriptorImageInfo
        {
            Sampler = default,
            ImageView = _accumImageView,
            ImageLayout = ImageLayout.General
        };
        var cameraInfo = new DescriptorBufferInfo
        {
            Buffer = _cameraBuffer,
            Offset = 0,
            Range = (ulong)sizeof(GpuCamera)
        };
        var sphereInfo = new DescriptorBufferInfo { Buffer = _sphereBuffer, Offset = 0, Range = Vk.WholeSize };
        var triangleInfo = new DescriptorBufferInfo { Buffer = _triangleBuffer, Offset = 0, Range = Vk.WholeSize };
        var nodeInfo = new DescriptorBufferInfo { Buffer = _nodeBuffer, Offset = 0, Range = Vk.WholeSize };
        var sceneBoundsInfo = new DescriptorBufferInfo { Buffer = _sceneBoundsBuffer, Offset = 0, Range = Vk.WholeSize };
        var materialInfo = new DescriptorBufferInfo { Buffer = _materialBuffer, Offset = 0, Range = Vk.WholeSize };
        var lightInfo = new DescriptorBufferInfo { Buffer = _lightBuffer, Offset = 0, Range = Vk.WholeSize };

        // Весь массив текстур должен быть заполнен валидными дескрипторами (partially bound
        // мы не включали), поэтому незанятые слоты заполняются фолбэк-текстурой 1x1 —
        // она всегда последняя в _textureViews.
        var fallbackView = _textureViews[_textureViews.Count - 1];
        var textureInfos = new DescriptorImageInfo[MaxTextures];
        for (int i = 0; i < MaxTextures; i++)
        {
            textureInfos[i] = new DescriptorImageInfo
            {
                Sampler = _sampler,
                ImageView = i < _textureViews.Count - 1 ? _textureViews[i] : fallbackView,
                ImageLayout = ImageLayout.ShaderReadOnlyOptimal
            };
        }

        var writes = stackalloc WriteDescriptorSet[10];
        writes[0] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _descriptorSet,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &imageInfo
        };
        writes[8] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _descriptorSet,
            DstBinding = 8,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageImage,
            PImageInfo = &accumImageInfo
        };
        writes[1] = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _descriptorSet,
            DstBinding = 1,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.UniformBuffer,
            PBufferInfo = &cameraInfo
        };

        fixed (DescriptorImageInfo* pTextureInfos = textureInfos)
        {
            writes[6] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _descriptorSet,
                DstBinding = 6,
                DescriptorCount = MaxTextures,
                DescriptorType = DescriptorType.CombinedImageSampler,
                PImageInfo = pTextureInfos
            };

            var bufferInfos = stackalloc DescriptorBufferInfo*[5];
            bufferInfos[0] = &sphereInfo;
            bufferInfos[1] = &triangleInfo;
            bufferInfos[2] = &nodeInfo;
            bufferInfos[3] = &materialInfo;
            bufferInfos[4] = &lightInfo;

            for (uint i = 0; i < 4; i++)
            {
                writes[2 + i] = new WriteDescriptorSet
                {
                    SType = StructureType.WriteDescriptorSet,
                    DstSet = _descriptorSet,
                    DstBinding = 2 + i,
                    DescriptorCount = 1,
                    DescriptorType = DescriptorType.StorageBuffer,
                    PBufferInfo = bufferInfos[i]
                };
            }

            writes[7] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _descriptorSet,
                DstBinding = 7,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = bufferInfos[4]
            };

            writes[9] = new WriteDescriptorSet
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _descriptorSet,
                DstBinding = 9,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.StorageBuffer,
                PBufferInfo = &sceneBoundsInfo
            };

            _vk.UpdateDescriptorSets(_device, 10, writes, 0, null);
        }
    }

    private void CreateComputePipeline()
    {
        var shaderModule = CreateShaderModule(Path.Combine("shaders", "shader.comp"), ShaderKind.ComputeShader);

        var setLayout = _descriptorSetLayout;
        var layoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout
        };
        ThrowIfFailed(_vk.CreatePipelineLayout(_device, in layoutInfo, null, out _pipelineLayout),
            "создать PipelineLayout");

        // Имя точки входа должно жить до конца вызова CreateComputePipelines, поэтому fixed.
        var entryPoint = Encoding.UTF8.GetBytes("main\0");
        fixed (byte* pEntryPoint = entryPoint)
        {
            var stageInfo = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.ComputeBit,
                Module = shaderModule,
                PName = pEntryPoint
            };
            var pipelineInfo = new ComputePipelineCreateInfo
            {
                SType = StructureType.ComputePipelineCreateInfo,
                Stage = stageInfo,
                Layout = _pipelineLayout
            };
            var pipeline = _computePipeline;
            ThrowIfFailed(_vk.CreateComputePipelines(_device, default, 1, &pipelineInfo, null, &pipeline),
                "создать compute pipeline");
            _computePipeline = pipeline;
        }

        // Модуль нужен только на момент создания pipeline.
        _vk.DestroyShaderModule(_device, shaderModule, null);
    }

    private void CreateCommandsAndSync()
    {
        var poolInfo = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            // Командный буфер перезаписывается каждый кадр, поэтому пул должен разрешать
            // сброс отдельных буферов.
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
            QueueFamilyIndex = _queueFamilyIndex
        };
        ThrowIfFailed(_vk.CreateCommandPool(_device, in poolInfo, null, out _commandPool),
            "создать CommandPool");

        var allocInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1
        };
        var commandBuffer = _commandBuffer;
        ThrowIfFailed(_vk.AllocateCommandBuffers(_device, in allocInfo, &commandBuffer),
            "выделить CommandBuffer");
        _commandBuffer = commandBuffer;

        var semaphoreInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        ThrowIfFailed(_vk.CreateSemaphore(_device, in semaphoreInfo, null, out _imageAvailableSemaphore),
            "создать семафор");
        CreateRenderFinishedSemaphores();

        // Стартует в signalled-состоянии, чтобы первый же кадр прошёл WaitForFences.
        var fenceInfo = new FenceCreateInfo
        {
            SType = StructureType.FenceCreateInfo,
            Flags = FenceCreateFlags.SignaledBit
        };
        ThrowIfFailed(_vk.CreateFence(_device, in fenceInfo, null, out _inFlightFence), "создать Fence");
    }

    // По семафору на картинку swapchain (см. объявление _renderFinishedSemaphores).
    // Пересоздаётся вместе со swapchain: число картинок может измениться.
    private void CreateRenderFinishedSemaphores()
    {
        var semaphoreInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        _renderFinishedSemaphores = new Semaphore[_swapchainImages.Length];
        for (int i = 0; i < _renderFinishedSemaphores.Length; i++)
        {
            ThrowIfFailed(_vk.CreateSemaphore(_device, in semaphoreInfo, null, out _renderFinishedSemaphores[i]),
                "создать семафор");
        }
    }

    private void DestroyRenderFinishedSemaphores()
    {
        foreach (var semaphore in _renderFinishedSemaphores)
        {
            if (semaphore.Handle != 0) _vk.DestroySemaphore(_device, semaphore, null);
        }
        _renderFinishedSemaphores = Array.Empty<Semaphore>();
    }

    // Вызывается из Form1 при изменении сцены. Может прийти до создания Vulkan-хэндла —
    // тогда сцена откладывается до конца инициализации.
    public void SetScene(GpuSceneData scene)
    {
        lock (_renderLock)
        {
            // Любая смена сцены сбрасывает накопление кадров (см. RenderFrame).
            _sceneVersion++;

            if (!_initialized)
            {
                _pendingScene = scene;
                return;
            }

            _vk.DeviceWaitIdle(_device);
            UploadScene(scene);
        }
    }

    private void CreateSampler()
    {
        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Linear,
            MinFilter = Filter.Linear,
            // Трилинейная фильтрация по сгенерированной мип-цепочке (MaxLod с запасом —
            // реальный предел задаёт LevelCount каждой вьюшки).
            MipmapMode = SamplerMipmapMode.Linear,
            // CPU-версия клампит UV к краям текстуры (_validateRange в TextureMaterial).
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MaxLod = 16
        };
        ThrowIfFailed(_vk.CreateSampler(_device, in samplerInfo, null, out _sampler), "создать Sampler");
    }

    private void UploadScene(GpuSceneData scene)
    {
        DestroySceneBuffers();
        DestroyTextures();

        _sphereCount = scene.Spheres.Length;
        _triangleCount = scene.Triangles.Length;
        _lightCount = scene.Lights.Length;

        CreateDeviceLocalBuffer(scene.Spheres, BufferUsageFlags.StorageBufferBit,
            out _sphereBuffer, out _sphereBufferMemory);
        CreateDeviceLocalBuffer(scene.Triangles, BufferUsageFlags.StorageBufferBit,
            out _triangleBuffer, out _triangleBufferMemory);
        CreateDeviceLocalBuffer(scene.BvhNodes, BufferUsageFlags.StorageBufferBit,
            out _nodeBuffer, out _nodeBufferMemory);
        // Бокс квантования границ узлов — один элемент, даже если треугольников нет.
        CreateDeviceLocalBuffer(new[] { scene.Bounds }, BufferUsageFlags.StorageBufferBit,
            out _sceneBoundsBuffer, out _sceneBoundsBufferMemory);
        CreateDeviceLocalBuffer(scene.Materials, BufferUsageFlags.StorageBufferBit,
            out _materialBuffer, out _materialBufferMemory);
        CreateDeviceLocalBuffer(scene.Lights, BufferUsageFlags.StorageBufferBit,
            out _lightBuffer, out _lightBufferMemory);

        foreach (var texture in scene.Textures)
        {
            if (_textureViews.Count >= MaxTextures - 1)
            {
                Console.WriteLine($"Текстур больше {MaxTextures}, лишние пропущены.");
                break;
            }

            CreateTextureImage(texture);
        }

        // Фолбэк 1x1 всегда последний: им заполняются незанятые слоты массива текстур.
        CreateTextureImage(new GpuTexture
        {
            Width = 1,
            Height = 1,
            Pixels = new byte[] { 255, 255, 255, 255 },
            Srgb = false
        });

        if (_descriptorSet.Handle != 0)
        {
            UpdateDescriptors();
        }
    }

    // Выгружает текстуру в device-local VkImage через staging-буфер: переход
    // Undefined -> TransferDst, копия, переход в ShaderReadOnly.
    private void CreateTextureImage(GpuTexture texture)
    {
        var format = texture.Srgb ? Format.R8G8B8A8Srgb : Format.R8G8B8A8Unorm;
        var size = (ulong)texture.Pixels.Length;

        CreateBuffer(size, BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
            out var staging, out var stagingMemory);

        void* mapped;
        ThrowIfFailed(_vk.MapMemory(_device, stagingMemory, 0, size, 0, &mapped),
            "отобразить staging-буфер текстуры");
        fixed (byte* src = texture.Pixels)
        {
            System.Buffer.MemoryCopy(src, mapped, (long)size, (long)size);
        }
        _vk.UnmapMemory(_device, stagingMemory);

        // Полная мип-цепочка: без неё сэмплер читает только уровень 0, и любая мелкая
        // деталь вдали (волосы на руке, ткань) превращается в точечный шум — точечный
        // сэмпл случайного тексела вместо усреднённого цвета.
        var mipLevels = (uint)(MathF.Floor(MathF.Log2(Math.Max(texture.Width, texture.Height))) + 1);

        var imageInfo = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = format,
            Extent = new Extent3D((uint)texture.Width, (uint)texture.Height, 1),
            MipLevels = mipLevels,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            // TransferSrc нужен самим мипам: каждый уровень читается блитом в следующий.
            Usage = ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        ThrowIfFailed(_vk.CreateImage(_device, in imageInfo, null, out var image), "создать текстуру");

        _vk.GetImageMemoryRequirements(_device, image, out var memReqs);
        var allocInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = memReqs.Size,
            MemoryTypeIndex = FindMemoryType(memReqs.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        ThrowIfFailed(_vk.AllocateMemory(_device, in allocInfo, null, out var memory),
            "выделить память текстуры");
        ThrowIfFailed(_vk.BindImageMemory(_device, image, memory, 0), "привязать память текстуры");

        ExecuteOneTimeCommands(commandBuffer =>
        {
            var toTransferDst = CreateImageBarrier(image, ImageLayout.Undefined, ImageLayout.TransferDstOptimal,
                0, AccessFlags.TransferWriteBit);
            _vk.CmdPipelineBarrier(commandBuffer,
                PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit,
                0, 0, null, 0, null, 1, &toTransferDst);

            var copy = new BufferImageCopy
            {
                BufferOffset = 0,
                BufferRowLength = 0,
                BufferImageHeight = 0,
                ImageSubresource = new ImageSubresourceLayers
                {
                    AspectMask = ImageAspectFlags.ColorBit,
                    MipLevel = 0,
                    BaseArrayLayer = 0,
                    LayerCount = 1
                },
                ImageOffset = new Offset3D(0, 0, 0),
                ImageExtent = new Extent3D((uint)texture.Width, (uint)texture.Height, 1)
            };
            _vk.CmdCopyBufferToImage(commandBuffer, staging, image, ImageLayout.TransferDstOptimal, 1, &copy);

            // Мип-цепочка: каждый уровень — блит предыдущего с линейной фильтрацией.
            // По дороге уровни переводятся в ShaderReadOnly: уровень i-1 сначала
            // источник блита (TransferSrc), потом читаемый шейдером.
            var mipWidth = texture.Width;
            var mipHeight = texture.Height;
            for (uint level = 1; level < mipLevels; level++)
            {
                var toTransferSrc = CreateImageBarrier(image, ImageLayout.TransferDstOptimal, ImageLayout.TransferSrcOptimal,
                    AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit, level - 1);
                _vk.CmdPipelineBarrier(commandBuffer,
                    PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
                    0, 0, null, 0, null, 1, &toTransferSrc);

                var nextWidth = Math.Max(1, mipWidth / 2);
                var nextHeight = Math.Max(1, mipHeight / 2);
                var blit = new ImageBlit
                {
                    SrcSubresource = new ImageSubresourceLayers
                    {
                        AspectMask = ImageAspectFlags.ColorBit,
                        MipLevel = level - 1,
                        BaseArrayLayer = 0,
                        LayerCount = 1
                    },
                    DstSubresource = new ImageSubresourceLayers
                    {
                        AspectMask = ImageAspectFlags.ColorBit,
                        MipLevel = level,
                        BaseArrayLayer = 0,
                        LayerCount = 1
                    }
                };
                blit.SrcOffsets[0] = new Offset3D(0, 0, 0);
                blit.SrcOffsets[1] = new Offset3D(mipWidth, mipHeight, 1);
                blit.DstOffsets[0] = new Offset3D(0, 0, 0);
                blit.DstOffsets[1] = new Offset3D(nextWidth, nextHeight, 1);
                _vk.CmdBlitImage(commandBuffer,
                    image, ImageLayout.TransferSrcOptimal,
                    image, ImageLayout.TransferDstOptimal,
                    1, &blit, Filter.Linear);

                var levelDone = CreateImageBarrier(image, ImageLayout.TransferSrcOptimal, ImageLayout.ShaderReadOnlyOptimal,
                    AccessFlags.TransferReadBit, AccessFlags.ShaderReadBit, level - 1);
                _vk.CmdPipelineBarrier(commandBuffer,
                    PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
                    0, 0, null, 0, null, 1, &levelDone);

                mipWidth = nextWidth;
                mipHeight = nextHeight;
            }

            var toShaderRead = CreateImageBarrier(image, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal,
                AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit, mipLevels - 1);
            _vk.CmdPipelineBarrier(commandBuffer,
                PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
                0, 0, null, 0, null, 1, &toShaderRead);
        });

        _vk.DestroyBuffer(_device, staging, null);
        _vk.FreeMemory(_device, stagingMemory, null);

        var viewInfo = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = ImageViewType.Type2D,
            Format = format,
            SubresourceRange = new ImageSubresourceRange
            {
                AspectMask = ImageAspectFlags.ColorBit,
                BaseMipLevel = 0,
                LevelCount = mipLevels,
                BaseArrayLayer = 0,
                LayerCount = 1
            }
        };
        ThrowIfFailed(_vk.CreateImageView(_device, in viewInfo, null, out var view),
            "создать ImageView текстуры");

        _textureImages.Add(image);
        _textureMemories.Add(memory);
        _textureViews.Add(view);
    }

    private void DestroyTextures()
    {
        foreach (var view in _textureViews) _vk.DestroyImageView(_device, view, null);
        foreach (var image in _textureImages) _vk.DestroyImage(_device, image, null);
        foreach (var memory in _textureMemories) _vk.FreeMemory(_device, memory, null);
        _textureViews.Clear();
        _textureImages.Clear();
        _textureMemories.Clear();
    }

    // Статичные данные выгружаются через staging-буфер: host-visible память на дискретном
    // GPU либо медленная, либо сильно ограничена по размеру, поэтому большие буферы живут
    // в device-local памяти и наполняются одной копией через Transfer-очередь команд.
    private void CreateDeviceLocalBuffer<T>(T[] data, BufferUsageFlags usage,
        out Buffer buffer, out DeviceMemory memory) where T : unmanaged
    {
        // Нулевой размер буфера недопустим, а пустой массив — нормальная ситуация
        // (например, в сцене нет сфер), поэтому выделяем один фиктивный элемент.
        var source = data.Length > 0 ? data : new T[1];
        var size = (ulong)(source.Length * sizeof(T));

        CreateBuffer(size, BufferUsageFlags.TransferSrcBit,
            MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit,
            out var staging, out var stagingMemory);

        void* mapped;
        ThrowIfFailed(_vk.MapMemory(_device, stagingMemory, 0, size, 0, &mapped),
            "отобразить staging-буфер");
        fixed (T* src = source)
        {
            System.Buffer.MemoryCopy(src, mapped, (long)size, (long)size);
        }
        _vk.UnmapMemory(_device, stagingMemory);

        CreateBuffer(size, usage | BufferUsageFlags.TransferDstBit,
            MemoryPropertyFlags.DeviceLocalBit, out var deviceBuffer, out var deviceMemory);

        ExecuteOneTimeCommands(commandBuffer =>
        {
            var copy = new BufferCopy { Size = size };
            _vk.CmdCopyBuffer(commandBuffer, staging, deviceBuffer, 1, &copy);
            var barrier = new BufferMemoryBarrier
            {
                SType = StructureType.BufferMemoryBarrier,
                SrcAccessMask = AccessFlags.TransferWriteBit,
                DstAccessMask = AccessFlags.ShaderReadBit,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Buffer = deviceBuffer,
                Offset = 0,
                Size = size
            };
            _vk.CmdPipelineBarrier(commandBuffer,
                PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
                0, 0, null, 1, &barrier, 0, null);
        });

        _vk.DestroyBuffer(_device, staging, null);
        _vk.FreeMemory(_device, stagingMemory, null);

        buffer = deviceBuffer;
        memory = deviceMemory;
    }

    // Один кадр: acquire -> dispatch -> copy -> present. Вызывается из фонового потока Form1.
    public void RenderFrame(Vector3 cameraPosition, Matrix4x4 rotation, int samplesPerAxis)
    {
        if (!_initialized) return;

        lock (_renderLock)
        {
            if (_swapchainExtent.Width == 0 || _swapchainExtent.Height == 0) return;

            // Ждём завершения прошлого кадра: командный буфер один, перезаписывать его,
            // пока GPU его выполняет, нельзя.
            var fence = _inFlightFence;
            _vk.WaitForFences(_device, 1, &fence, true, ulong.MaxValue);

            uint imageIndex = 0;
            var acquireResult = _swapchainExt.AcquireNextImage(_device, _swapchain, ulong.MaxValue,
                _imageAvailableSemaphore, default, ref imageIndex);
            if (acquireResult == Result.ErrorOutOfDateKhr)
            {
                RecreateSwapchain();
                return;
            }

            if (acquireResult != Result.Success && acquireResult != Result.SuboptimalKhr)
            {
                throw new Exception($"AcquireNextImage вернул {acquireResult}");
            }

            // Накопление кадров: пока камера и параметры, влияющие на картинку, не менялись,
            // счётчик растёт и шейдер усредняет кадры. Любое изменение — сброс суммы.
            var aoSamples = GlobalLightningParameters.AmbientOcclusionSamples;
            var aoRadius = GlobalLightningParameters.AmbientOcclusionRadius;
            var shadowSamples = GlobalLightningParameters.ShadowSamples;
            var exposure = GlobalLightningParameters.Exposure;
            var ambientIntensity = (float)GlobalLightningParameters.AmbientIntensity;
            var edgeColorRaw = MeshObject.EdgeColor;
            var edgeColor = new Vector3(edgeColorRaw.R, edgeColorRaw.G, edgeColorRaw.B);
            var edgeWidth = MeshObject.ShowEdges ? MeshObject.EdgeWidth : 0f;
            bool frameChanged = cameraPosition != _lastCameraPosition
                || rotation != _lastRotation
                || samplesPerAxis != _lastSamplesPerAxis
                || aoSamples != _lastAoSamples
                || aoRadius != _lastAoRadius
                || shadowSamples != _lastShadowSamples
                || exposure != _lastExposure
                || ambientIntensity != _lastAmbientIntensity
                || edgeWidth != _lastEdgeWidth
                || edgeColor != _lastEdgeColor
                || _sceneVersion != _lastSceneVersion;
            if (frameChanged)
            {
                _accumulatedCount = 0;
                _lastCameraPosition = cameraPosition;
                _lastRotation = rotation;
                _lastSamplesPerAxis = samplesPerAxis;
                _lastAoSamples = aoSamples;
                _lastAoRadius = aoRadius;
                _lastShadowSamples = shadowSamples;
                _lastExposure = exposure;
                _lastAmbientIntensity = ambientIntensity;
                _lastEdgeWidth = edgeWidth;
                _lastEdgeColor = edgeColor;
                _lastSceneVersion = _sceneVersion;
            }
            else if (_accumulatedCount < 60000)
            {
                // Потолок на случай float-точности: суммы дальше перестают менять среднее.
                _accumulatedCount++;
            }
            _frameSeed++;

            // Динамическое разрешение: «движущиеся» кадры рендерятся в пониженном
            // масштабе ради отзывчивости, стоячие — в полном и с накоплением.
            var renderScale = frameChanged ? PreviewRenderScale : 1f;
            if (renderScale != _renderScale)
            {
                RecreateRenderImages(renderScale);
            }

            // Камера ушла на GPU через перманентно отображённый UBO. Подсветка рёбер
            // читается из статических флагов MeshObject каждый кадр — переключается
            // на лету, без перевыгрузки сцены.
            *(GpuCamera*)_cameraMapped = new GpuCamera
            {
                Rotation = rotation,
                Position = new Vector4(cameraPosition, 0),
                SphereCount = _sphereCount,
                TriangleCount = _triangleCount,
                LightCount = _lightCount,
                EdgeWidth = edgeWidth,
                EdgeColor = edgeColor,
                SamplesPerAxis = samplesPerAxis,
                AmbientOcclusionSamples = aoSamples,
                AmbientOcclusionRadius = aoRadius,
                ShadowSamples = shadowSamples,
                AccumulatedCount = _accumulatedCount,
                FrameSeed = _frameSeed,
                Exposure = exposure,
                AmbientIntensity = ambientIntensity
            };

            _vk.ResetFences(_device, 1, &fence);
            _vk.ResetCommandBuffer(_commandBuffer, 0);
            RecordCommandBuffer(imageIndex);

            var waitSemaphore = _imageAvailableSemaphore;
            var signalSemaphore = _renderFinishedSemaphores[imageIndex];
            var waitStage = PipelineStageFlags.TransferBit;
            var commandBuffer = _commandBuffer;
            var submitInfo = new SubmitInfo
            {
                SType = StructureType.SubmitInfo,
                WaitSemaphoreCount = 1,
                PWaitSemaphores = &waitSemaphore,
                PWaitDstStageMask = &waitStage,
                CommandBufferCount = 1,
                PCommandBuffers = &commandBuffer,
                SignalSemaphoreCount = 1,
                PSignalSemaphores = &signalSemaphore
            };
            ThrowIfFailed(_vk.QueueSubmit(_graphicsQueue, 1, in submitInfo, _inFlightFence), "отправить кадр в очередь");

            var swapchain = _swapchain;
            var presentInfo = new PresentInfoKHR
            {
                SType = StructureType.PresentInfoKhr,
                WaitSemaphoreCount = 1,
                PWaitSemaphores = &signalSemaphore,
                SwapchainCount = 1,
                PSwapchains = &swapchain,
                PImageIndices = &imageIndex
            };
            var presentResult = _swapchainExt.QueuePresent(_graphicsQueue, in presentInfo);
            if (presentResult == Result.ErrorOutOfDateKhr || presentResult == Result.SuboptimalKhr)
            {
                RecreateSwapchain();
            }
            else if (presentResult != Result.Success)
            {
                throw new Exception($"QueuePresent вернул {presentResult}");
            }
        }
    }

    private void RecordCommandBuffer(uint imageIndex)
    {
        var beginInfo = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };
        ThrowIfFailed(_vk.BeginCommandBuffer(_commandBuffer, in beginInfo), "начать запись команд");

        // Storage image постоянно живёт в layout General (его умеют и читать, и писать),
        // поэтому барьеры здесь только про память и порядок выполнения, а не про layout.
        // 1. Копирование прошлого кадра должно дочитать картинку до того, как шейдер
        //    начнёт писать в неё снова.
        var preDispatchBarrier = CreateImageBarrier(_storageImage, ImageLayout.General, ImageLayout.General,
            AccessFlags.TransferReadBit, AccessFlags.ShaderWriteBit);
        _vk.CmdPipelineBarrier(_commandBuffer,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ComputeShaderBit,
            0, 0, null, 0, null, 1, &preDispatchBarrier);

        var accumulationBarrier = CreateImageBarrier(_accumImage, ImageLayout.General, ImageLayout.General,
            AccessFlags.ShaderWriteBit, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit);
        _vk.CmdPipelineBarrier(_commandBuffer,
            PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.ComputeShaderBit,
            0, 0, null, 0, null, 1, &accumulationBarrier);

        _vk.CmdBindPipeline(_commandBuffer, PipelineBindPoint.Compute, _computePipeline);
        var descriptorSet = _descriptorSet;
        _vk.CmdBindDescriptorSets(_commandBuffer, PipelineBindPoint.Compute, _pipelineLayout,
            0, 1, &descriptorSet, 0, null);

        uint groupsX = (_renderExtent.Width + WorkGroupSize - 1) / WorkGroupSize;
        uint groupsY = (_renderExtent.Height + WorkGroupSize - 1) / WorkGroupSize;
        _vk.CmdDispatch(_commandBuffer, groupsX, groupsY, 1);

        // 2. Шейдер должен дописать картинку до того, как её начнёт читать блит.
        var postDispatchBarrier = CreateImageBarrier(_storageImage, ImageLayout.General, ImageLayout.General,
            AccessFlags.ShaderWriteBit, AccessFlags.TransferReadBit);
        _vk.CmdPipelineBarrier(_commandBuffer,
            PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.TransferBit,
            0, 0, null, 0, null, 1, &postDispatchBarrier);

        // 3. Картинка swapchain переводится в TransferDst (старое содержимое не нужно —
        //    Undefined, блит перезапишет её целиком).
        var toTransferDst = CreateImageBarrier(_swapchainImages[imageIndex],
            ImageLayout.Undefined, ImageLayout.TransferDstOptimal,
            0, AccessFlags.TransferWriteBit);
        _vk.CmdPipelineBarrier(_commandBuffer,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit,
            0, 0, null, 0, null, 1, &toTransferDst);

        var subresource = new ImageSubresourceLayers
        {
            AspectMask = ImageAspectFlags.ColorBit,
            MipLevel = 0,
            BaseArrayLayer = 0,
            LayerCount = 1
        };
        // Блит вместо копирования: холст может быть меньше swapchain (динамическое
        // разрешение), масштабирование делает GPU с фильтром из CreateStorageImage.
        var blit = new ImageBlit
        {
            SrcSubresource = subresource,
            DstSubresource = subresource
        };
        blit.SrcOffsets[0] = new Offset3D(0, 0, 0);
        blit.SrcOffsets[1] = new Offset3D((int)_renderExtent.Width, (int)_renderExtent.Height, 1);
        blit.DstOffsets[0] = new Offset3D(0, 0, 0);
        blit.DstOffsets[1] = new Offset3D((int)_swapchainExtent.Width, (int)_swapchainExtent.Height, 1);
        _vk.CmdBlitImage(_commandBuffer,
            _storageImage, ImageLayout.General,
            _swapchainImages[imageIndex], ImageLayout.TransferDstOptimal,
            1, &blit, _blitFilter);

        // 4. И обратно в PresentSrc для показа на экране.
        var toPresent = CreateImageBarrier(_swapchainImages[imageIndex],
            ImageLayout.TransferDstOptimal, ImageLayout.PresentSrcKhr,
            AccessFlags.TransferWriteBit, 0);
        _vk.CmdPipelineBarrier(_commandBuffer,
            PipelineStageFlags.TransferBit, PipelineStageFlags.BottomOfPipeBit,
            0, 0, null, 0, null, 1, &toPresent);

        ThrowIfFailed(_vk.EndCommandBuffer(_commandBuffer), "завершить запись команд");
    }

    private void RecreateSwapchain()
    {
        if (Width == 0 || Height == 0) return;

        _vk.DeviceWaitIdle(_device);

        if (_swapchain.Handle != 0)
        {
            _swapchainExt.DestroySwapchain(_device, _swapchain, null);
            _swapchain = default;
        }
        DestroyStorageImage();

        InitSwapchain();
        if (_swapchainExtent.Width == 0 || _swapchainExtent.Height == 0) return;

        // Семафоры презента привязаны к картинкам swapchain — пересоздаём под новый набор.
        // Старые безопасно удалять: выше DeviceWaitIdle, все ожидания презентов поглощены.
        DestroyRenderFinishedSemaphores();
        CreateRenderFinishedSemaphores();

        CreateStorageImage();
        TransitionStorageImageLayout(_storageImage,
            ImageLayout.Undefined, ImageLayout.General,
            0, AccessFlags.ShaderWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ComputeShaderBit);
        TransitionStorageImageLayout(_accumImage,
            ImageLayout.Undefined, ImageLayout.General,
            0, AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.ComputeShaderBit);
        UpdateDescriptors();

        // Свежий accumulation-буфер содержит мусор — без сброса шейдер приплюсует его
        // к сумме, и среднее будет тысячи кадров сползать с белого обратно к картинке.
        _accumulatedCount = 0;
    }

    // Одноразовый командный буфер: записали, отправили, дождались, освободили.
    // Используется для layout-переходов и копирования staging-буферов.
    private void ExecuteOneTimeCommands(Action<CommandBuffer> record)
    {
        var allocInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _commandPool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1
        };
        CommandBuffer commandBuffer;
        ThrowIfFailed(_vk.AllocateCommandBuffers(_device, in allocInfo, &commandBuffer),
            "выделить одноразовый CommandBuffer");

        var beginInfo = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };
        _vk.BeginCommandBuffer(commandBuffer, in beginInfo);

        record(commandBuffer);

        _vk.EndCommandBuffer(commandBuffer);

        var submitInfo = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            CommandBufferCount = 1,
            PCommandBuffers = &commandBuffer
        };
        ThrowIfFailed(_vk.QueueSubmit(_graphicsQueue, 1, in submitInfo, default),
            "отправить одноразовые команды");
        _vk.QueueWaitIdle(_graphicsQueue);

        _vk.FreeCommandBuffers(_device, _commandPool, 1, &commandBuffer);
    }

    private void TransitionStorageImageLayout(
        Image image,
        ImageLayout oldLayout, ImageLayout newLayout,
        AccessFlags srcAccess, AccessFlags dstAccess,
        PipelineStageFlags srcStage, PipelineStageFlags dstStage) =>
        ExecuteOneTimeCommands(commandBuffer =>
        {
            var barrier = CreateImageBarrier(image, oldLayout, newLayout, srcAccess, dstAccess);
            _vk.CmdPipelineBarrier(commandBuffer, srcStage, dstStage, 0, 0, null, 0, null, 1, &barrier);
        });

    private ShaderModule CreateShaderModule(string path, ShaderKind kind)
    {
        var options = _shaderC.CompileOptionsInitialize();
        _shaderC.CompileOptionsSetOptimizationLevel(options, OptimizationLevel.Performance);
        var compiler = _shaderC.CompilerInitialize();

        // Исходник передаётся байтами, а не строкой: у строкового вызова размер задаётся
        // в байтах, а string.Length считает символы — для UTF-8 комментариев на русском
        // это разные числа, и исходник обрезался посередине.
        var shaderBytes = File.ReadAllBytes(path);
        fixed (byte* pShaderBytes = shaderBytes)
        {
            var result = _shaderC.CompileIntoSpv(
                compiler,
                pShaderBytes,
                (nuint)shaderBytes.Length,
                kind,
                Path.GetFileName(path),
                "main",
                options
            );

            if (_shaderC.ResultGetCompilationStatus(result) != CompilationStatus.Success)
            {
                var errorString = Marshal.PtrToStringUTF8((IntPtr)_shaderC.ResultGetErrorMessage(result));
                _shaderC.ResultRelease(result);
                _shaderC.CompileOptionsRelease(options);
                _shaderC.CompilerRelease(compiler);
                throw new Exception($"Ошибка компиляции {path}: {errorString}");
            }

            byte* spvBytes = _shaderC.ResultGetBytes(result);
            nuint spvLength = _shaderC.ResultGetLength(result);

            var createInfo = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = spvLength,
                PCode = (uint*)spvBytes
            };
            ThrowIfFailed(_vk.CreateShaderModule(_device, in createInfo, null, out var shaderModule),
                $"создать ShaderModule для {path}");

            _shaderC.ResultRelease(result);
            _shaderC.CompileOptionsRelease(options);
            _shaderC.CompilerRelease(compiler);

            return shaderModule;
        }
    }

    private void CreateBuffer(ulong size, BufferUsageFlags usage, MemoryPropertyFlags properties,
        out Buffer buffer, out DeviceMemory memory)
    {
        var bufferInfo = new BufferCreateInfo
        {
            SType = StructureType.BufferCreateInfo,
            Size = size,
            Usage = usage,
            SharingMode = SharingMode.Exclusive
        };
        ThrowIfFailed(_vk.CreateBuffer(_device, in bufferInfo, null, out buffer), "создать буфер");

        _vk.GetBufferMemoryRequirements(_device, buffer, out var memReqs);
        var allocInfo = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = memReqs.Size,
            MemoryTypeIndex = FindMemoryType(memReqs.MemoryTypeBits, properties)
        };
        ThrowIfFailed(_vk.AllocateMemory(_device, in allocInfo, null, out memory), "выделить память буфера");
        ThrowIfFailed(_vk.BindBufferMemory(_device, buffer, memory, 0), "привязать память буфера");
    }

    private uint FindMemoryType(uint typeFilter, MemoryPropertyFlags properties)
    {
        _vk.GetPhysicalDeviceMemoryProperties(_physicalDevice, out var memProperties);
        for (int i = 0; i < memProperties.MemoryTypeCount; i++)
        {
            if ((typeFilter & (1u << i)) != 0 &&
                (memProperties.MemoryTypes[i].PropertyFlags & properties) == properties)
            {
                return (uint)i;
            }
        }

        throw new Exception($"Подходящий тип памяти не найден (фильтр {typeFilter}, свойства {properties}).");
    }

    private static ImageMemoryBarrier CreateImageBarrier(
        Image image, ImageLayout oldLayout, ImageLayout newLayout,
        AccessFlags srcAccess, AccessFlags dstAccess, uint baseMipLevel = 0) =>
        new()
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = oldLayout,
            NewLayout = newLayout,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = image,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            SubresourceRange = new ImageSubresourceRange
            {
                AspectMask = ImageAspectFlags.ColorBit,
                BaseMipLevel = baseMipLevel,
                LevelCount = 1,
                BaseArrayLayer = 0,
                LayerCount = 1
            }
        };

    private void DestroySceneBuffers()
    {
        DestroyBufferAndMemory(ref _sphereBuffer, ref _sphereBufferMemory);
        DestroyBufferAndMemory(ref _triangleBuffer, ref _triangleBufferMemory);
        DestroyBufferAndMemory(ref _nodeBuffer, ref _nodeBufferMemory);
        DestroyBufferAndMemory(ref _sceneBoundsBuffer, ref _sceneBoundsBufferMemory);
        DestroyBufferAndMemory(ref _materialBuffer, ref _materialBufferMemory);
        DestroyBufferAndMemory(ref _lightBuffer, ref _lightBufferMemory);
    }

    private void DestroyBufferAndMemory(ref Buffer buffer, ref DeviceMemory memory)
    {
        if (buffer.Handle != 0)
        {
            _vk.DestroyBuffer(_device, buffer, null);
            buffer = default;
        }

        if (memory.Handle != 0)
        {
            _vk.FreeMemory(_device, memory, null);
            memory = default;
        }
    }

    private void DestroyStorageImage()
    {
        DestroyImage2D(ref _storageImageView, ref _storageImage, ref _storageImageMemory);
        DestroyImage2D(ref _accumImageView, ref _accumImage, ref _accumImageMemory);
    }

    private void DestroyImage2D(ref ImageView view, ref Image image, ref DeviceMemory memory)
    {
        if (view.Handle != 0)
        {
            _vk.DestroyImageView(_device, view, null);
            view = default;
        }

        if (image.Handle != 0)
        {
            _vk.DestroyImage(_device, image, null);
            image = default;
        }

        if (memory.Handle != 0)
        {
            _vk.FreeMemory(_device, memory, null);
            memory = default;
        }
    }

    private static void ThrowIfFailed(Result result, string action)
    {
        if (result != Result.Success)
        {
            throw new Exception($"Не удалось {action}: {result}");
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!_initialized) return;

        lock (_renderLock)
        {
            RecreateSwapchain();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_renderLock)
            {
                if (_device.Handle != 0)
                {
                    _vk.DeviceWaitIdle(_device);

                    DestroyStorageImage();

                    if (_cameraBuffer.Handle != 0)
                    {
                        _vk.UnmapMemory(_device, _cameraBufferMemory);
                        _vk.DestroyBuffer(_device, _cameraBuffer, null);
                        _vk.FreeMemory(_device, _cameraBufferMemory, null);
                    }

                    DestroySceneBuffers();
                    DestroyTextures();
                    if (_sampler.Handle != 0) _vk.DestroySampler(_device, _sampler, null);

                    if (_computePipeline.Handle != 0) _vk.DestroyPipeline(_device, _computePipeline, null);
                    if (_pipelineLayout.Handle != 0) _vk.DestroyPipelineLayout(_device, _pipelineLayout, null);
                    if (_descriptorPool.Handle != 0) _vk.DestroyDescriptorPool(_device, _descriptorPool, null);
                    if (_descriptorSetLayout.Handle != 0) _vk.DestroyDescriptorSetLayout(_device, _descriptorSetLayout, null);

                    if (_imageAvailableSemaphore.Handle != 0) _vk.DestroySemaphore(_device, _imageAvailableSemaphore, null);
                    DestroyRenderFinishedSemaphores();
                    if (_inFlightFence.Handle != 0) _vk.DestroyFence(_device, _inFlightFence, null);
                    if (_commandPool.Handle != 0) _vk.DestroyCommandPool(_device, _commandPool, null);

                    if (_swapchain.Handle != 0) _swapchainExt.DestroySwapchain(_device, _swapchain, null);

                    _vk.DestroyDevice(_device, null);
                    _device = default;
                }

                if (_surface.Handle != 0 && _surfaceExt != null)
                {
                    _surfaceExt.DestroySurface(_instance, _surface, null);
                    _surface = default;
                }

                if (_instance.Handle != 0)
                {
                    _vk.DestroyInstance(_instance, null);
                    _instance = default;
                }
            }
        }

        base.Dispose(disposing);
    }
}
