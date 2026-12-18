using System.Diagnostics;
using System.Numerics;
using Brutal.GlfwApi;
using Brutal.Numerics;
using Engine.Brutal.Gfx;
using Engine.Brutal.Rendering;
using Engine.Brutal.Ui;
using Engine.Core.Assets;
using Engine.Core.Rendering;
using Engine.Core.Scene;
using Engine.Core.Scripting;

namespace Engine.Brutal;

// Opens a window and draws every MeshRenderer in a scene each frame, with the game's UI on top.
// Uses the scene's first CameraComponent. Without one, the camera orbits the scene.
public sealed class BrutalPlayer
{
    // Text size of the game's UI, in screen points. The editor's play mode uses the same size.
    public const float UiFontSize = 18f;

    private readonly AssetCache _assets;
    private readonly string? _compiledShaders;
    private readonly GraphicsApi _graphics;

    // compiledShaders is a game's shaders file, which a game needs because it has no shader compiler. graphics is the API the project
    // chose; Metal falls back to Vulkan away from a Mac (see GraphicsApis.Resolve).
    public BrutalPlayer(AssetCache assets, string? compiledShaders = null, GraphicsApi graphics = GraphicsApi.Vulkan)
    {
        _assets = assets;
        _compiledShaders = compiledShaders;
        _graphics = GraphicsApis.Resolve(graphics);
    }

    // The game's own icon (its project's icon.png, see GameIcon) as PNG bytes, or null for Empire Engine's.
    public byte[]? IconPng { get; init; }

    // options is how the window opens, from the command line (see WindowOptions); without any, it is a 1280 x 720 window.
    public void Run(Scene scene, string title = "Empire Engine", WindowOptions? options = null)
    {
        options ??= new WindowOptions();
        var (width, height) = options.Size;
        if (_graphics == GraphicsApi.Vulkan) BundledVulkan.Prepare();
        if (!Glfw.Init())
            throw new InvalidOperationException("GLFW failed to initialize");
        try
        {
            Glfw.WindowHint(GlfwWindowHint.ClientApi, 0);
            var window = Glfw.CreateWindow(new GlfwWindow.CreateInfo
            {
                Title = title,
                Size = new int2(width, height),
            });
            AppIcon.Apply(window, IconPng);
            var fullscreen = new FullscreenToggle(new int2(width, height));
            if (options.Fullscreen == true) fullscreen.Enter(window, options.HasSize ? new int2(width, height) : null);
            try
            {
                RenderLoop(window, scene, fullscreen, options.HasSize && _graphics == GraphicsApi.Metal, width, height,
                           options.ShowFps == true);
            }
            finally
            {
                window.Dispose();
            }
        }
        finally
        {
            Glfw.Terminate();
        }
    }

    // exactPixels: the game draws exactly the pixels of the size it was asked for (see GlfwAppWindow)
    // showFps: the frame rate is drawn in the window's top right corner (-show-fps 1)
    private void RenderLoop(GlfwWindow window, Scene scene, FullscreenToggle fullscreen, bool exactPixels, int width, int height,
                            bool showFps = false)
    {
        // Declaration order matters: renderer, then shaders, then context (disposed in reverse).
        var appWindow = new GlfwAppWindow(window, exactPixels);
        using IGraphicsContext ctx = _graphics == GraphicsApi.Metal ? new Metal.MetalContext(appWindow) : new VulkanContext(appWindow, width, height);
        using var shaders = new ShaderLibrary((ctx as VulkanContext)?.Device, _compiledShaders);
        using var renderer = SceneRenderers.Create(ctx, shaders);
        using var uiCanvas = new Canvas2D(ctx, shaders, Canvas2D.DefaultFont(), UiFontSize, appWindow.ContentScale);

        // Every game opens with the Empire Engine and BRUTAL logos, before anything else loads or runs (the BRUTAL
        // License requires it). It can't be skipped.
        SplashScreen.Run(ctx, shaders, appWindow, uiCanvas);
        if (window.ShouldClose) return;

        var models = scene.All
            .SelectMany(o => o.Components.OfType<MeshRenderer>())
            .Select(c => c.Model)
            .Where(m => !string.IsNullOrEmpty(m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var uploaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // models from scenes loaded later are uploaded when first drawn
        var unreadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A model file that is missing or broken leaves its objects undrawn. The rest of the game still runs.
        bool Upload(string key)
        {
            if (uploaded.Contains(key)) return true;
            if (unreadable.Contains(key)) return false;
            try
            {
                renderer.UploadModel(key, _assets.GetModel(key));
                uploaded.Add(key);
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or System.Text.Json.JsonException)
            {
                Console.WriteLine($"Could not load {key}: {ex.Message}");
                unreadable.Add(key);
                return false;
            }
        }
        foreach (var key in models)
            Upload(key);
        if (renderer is BrutalRenderer vulkan)
            vulkan.AfterSceneDraws = cmd => VulkanScripts.Render(scene, cmd);
        else
            VulkanScripts.WarnUnavailable(scene);

        Engine.Core.Physics.PhysicsWorld.ModelLoader = _assets.GetModel;   // for mesh colliders
        Animator.ModelLoader = _assets.GetModel;                           // and for animations
        var terrains = new TerrainDrawer(_assets.GetImage, _assets.GetModel);
        var sprites = new SpriteDrawer(_assets.GetImage);
        var scriptMeshes = new ScriptMeshes();
        var (center, radius) = FitCamera(scene);
        var clock = Stopwatch.StartNew();
        double lastTime = 0;
        KeyboardInput.Bind(appWindow);
        GamepadInput.Bind();
        TextInput.Bind(window);
        float scroll = 0f;
        window.OnScroll += (_, offset) => scroll += (float)offset.Y;
        // The mouse is measured from the corner of the 16:9 game view, as in the editor, so clicks land on the UI and
        // mouse rays line up with the picture when the window is letterboxed.
        MouseInput.Bind(appWindow, () => GameArea(ctx, window), () =>
        {
            float amount = scroll;
            scroll = 0f;
            return amount;
        });

        var limiter = new FrameLimiter();
        var fps = new FpsCounter();
        while (!window.ShouldClose)
        {
            limiter.Wait(Time.targetFrameRate);   // before the frame's time is read, so a game's own pacing is part of it
            Glfw.PollEvents();
            fullscreen.Update(window);
            if (ctx.IsMinimized)
            {
                Thread.Sleep(16);
                continue;
            }

            double now = clock.Elapsed.TotalSeconds;
            float dt = (float)Math.Min(now - lastTime, 0.1);
            lastTime = now;
            SceneUpdate.Update(scene, dt);

            float aspect = VulkanContext.SceneAspect;
            var gameCam = FindCamera(scene);   // looked up every frame, since loading a scene can change the camera
            Matrix4x4 viewProj;
            Vector3 eye;
            if (gameCam is { } g)
            {
                eye = g.Obj.WorldMatrix.Translation;
                viewProj = g.Cam.View(g.Obj.WorldMatrix) * VulkanMath.ProjectionFor(g.Cam, aspect);
            }
            else
            {
                float angle = (float)clock.Elapsed.TotalSeconds * 0.4f;
                eye = center + new Vector3(MathF.Cos(angle) * radius, radius * 0.35f, MathF.Sin(angle) * radius);
                var view = Matrix4x4.CreateLookAt(eye, center, Vector3.UnitY);
                viewProj = view * VulkanMath.Projection(MathF.PI / 3f, aspect, 0.1f);
            }

            var gameArea = GameArea(ctx, window);
            Input.SetView(new Vector2(gameArea.Z, gameArea.W), viewProj);   // for Input.GetMouseRay and the game's UI

            // The scene camera's anti-aliasing; only does work when the setting changes.
            ctx.ApplyCamera(gameCam?.Cam);

            // The sky, ambient light and every light besides the sun.
            var (environment, lights) = SceneLighting.Collect(scene, eye);
            renderer.SetLighting(environment, lights, _assets.GetImage);

            var sun = FindSun(scene);
            terrains.Sync(renderer, scene);
            sprites.Sync(renderer, scene);
            scriptMeshes.Sweep(renderer);
            renderer.SetShadows(scene.Settings.Shadows && sun.Shadows, sun.ShadowStrength, sun.ShadowDistance, scene.Settings.ShadowResolution);
            renderer.BeginFrame(viewProj, eye, sun.Direction, sun.Radiance);
            foreach (var obj in scene.All)
                foreach (var mr in obj.Components.Each<MeshRenderer>())
                {
                    if (mr.Mesh is { } scriptMesh)
                    {
                        renderer.DrawModel(scriptMeshes.KeyFor(renderer, scriptMesh), obj.WorldMatrix, mr.Tint, mr.Pose);
                        continue;
                    }
                    if (mr.Model.Length == 0) continue;
                    if (Upload(mr.Model))
                        renderer.DrawModel(mr.Model, obj.WorldMatrix, mr.Tint, mr.Pose);
                }
            terrains.Draw(renderer, scene);
            sprites.Draw(renderer, scene);
            Particles.Draw(scene, renderer, eye);

            // The game's UI, in screen points over the game view; the canvas scales it to the framebuffer's pixels.
            uiCanvas.Begin();
            UiRenderer.Draw(scene, uiCanvas, gameArea);
            var points = new float2(Math.Max(window.Size.X, 1), Math.Max(window.Size.Y, 1));
            fps.Frame(clock.Elapsed.TotalSeconds);
            if (showFps) fps.Draw(uiCanvas, points.X);
            var pixelScale = new float2(appWindow.FramebufferSize.X / points.X, appWindow.FramebufferSize.Y / points.Y);
            renderer.EndFrame(pass => uiCanvas.Render(pass, points.X, points.Y, pixelScale));
        }

        ctx.WaitIdle();
        VulkanScripts.Release(scene);
    }

    // The 16:9 game view in the window's screen points: x, y, width, height.
    private static float4 GameArea(IGraphicsContext ctx, GlfwWindow window)
    {
        var vp = ctx.SceneViewport;
        return new float4(vp.X * window.Size.X, vp.Y * window.Size.Y, vp.Z * window.Size.X, vp.W * window.Size.Y);
    }

    // The scene's first camera and the object it sits on.
    private static (SceneObject Obj, CameraComponent Cam)? FindCamera(Scene scene)
    {
        foreach (var obj in scene.All)
            if (obj.Components.First<CameraComponent>() is { } cam)
                return (obj, cam);
        return null;
    }

    // Uses the scene's first DirectionalLight, or a default sun so lighting always has a source.
    private static DirectionalLight FindSun(Scene scene) =>
        SceneLighting.FindSun(scene)
        ?? new DirectionalLight();

    private static (Vector3 Center, float Radius) FitCamera(Scene scene)
    {
        var positions = scene.All.Select(o => o.Position).ToList();
        if (positions.Count == 0) return (Vector3.Zero, 5f);

        var center = Vector3.Zero;
        foreach (var p in positions) center += p;
        center /= positions.Count;

        float maxDist = positions.Max(p => Vector3.Distance(p, center));
        return (center, Math.Max(4f, maxDist * 1.5f + 3f));
    }
}
