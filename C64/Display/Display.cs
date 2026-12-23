

using C64.CPU;
using Silk.NET.OpenGL;
using System.Diagnostics;
using System.IO.Compression;
using static SDL2.SDL;

namespace C64.Display
{

    internal sealed class Display : IDisposable
    {
        public const int ScreenW = 320;
        public const int ScreenH = 200;

        public const int FrameW = 384;
        public const int FrameH = 272;
        private const int MonitorImageW = 688;
        private const int MonitorImageH = 701;
        private const int MonitorScreenX = 90;
        private const int MonitorScreenY = 83;
        private const int MonitorScreenW = 508;
        private const int MonitorScreenH = 423;
        private const double MonitorScreenOverscan = 1.08;
        private const int FramePlayfieldX = (FrameW - ScreenW) / 2;
        private const int FramePlayfieldY = (FrameH - ScreenH) / 2;
        private const int FrameFirstRasterLine = VisibleTop - FramePlayfieldY;
        private const int FrameLastRasterLine = FrameFirstRasterLine + FrameH - 1;

        private const int PalRasterLines = 312;
        private const int CyclesPerRasterLine = 63;
        // Raster cycle indices are zero-based. PAL cycle 14 samples RC.
        private const int BadLineBaStart = 11;
        private const int RowCounterCycle = 13;
        private const int MatrixFetchEnd = 54;
        private const int SpriteBaStart = 54;

        private const int VisibleTop = 51;

        private static readonly int[] C64Palette =
        [
            unchecked((int)0xFF000000),
            unchecked((int)0xFFFFFFFF),
            unchecked((int)0xFF68372B),
            unchecked((int)0xFF70A4B2),
            unchecked((int)0xFF6F3D86),
            unchecked((int)0xFF588D43),
            unchecked((int)0xFF352879),
            unchecked((int)0xFFB8C76F),
            unchecked((int)0xFF6F4F25),
            unchecked((int)0xFF433900),
            unchecked((int)0xFF9A6759),
            unchecked((int)0xFF444444),
            unchecked((int)0xFF6C6C6C),
            unchecked((int)0xFF9AD284),
            unchecked((int)0xFF6C5EB5),
            unchecked((int)0xFF959595),
        ];

        private readonly CPU_6510 cpu;

        private byte[] charRom = [];

        private byte[] renderBuf = new byte[FrameW * FrameH * 4];
        private byte[] displayBuf = new byte[FrameW * FrameH * 4];
        private readonly byte[] presentationBuf = new byte[FrameW * FrameH * 4];
        private readonly object swapLock = new();

        private readonly bool[] fgLine = new bool[ScreenW];
        private readonly byte[] spriteLine = new byte[FrameW];
        private readonly bool[] spriteDisplayActive = new bool[8];
        private readonly int[] spriteDisplayFrameX = new int[8];
        private readonly int[] spriteDisplayMcBase = new int[8];
        private readonly byte[] spriteDisplayColor = new byte[8];
        private readonly bool[] spriteDisplayXExpand = new bool[8];
        private readonly bool[] spriteDisplayMulticolor = new bool[8];
        private readonly bool[] spriteDisplayPriority = new bool[8];
        private byte spriteRepeatMask;
        private byte spriteCrunchMask;
        private int spriteDisplayStateLine = -1;
        private bool horizontalBorderOpenedThisFrame;
        private bool verticalBorderOpenedThisFrame;

        private readonly byte[] cachedScreenRow = new byte[40];
        private readonly byte[] cachedColorRow = new byte[40];
        private readonly byte[] spritePointers = new byte[8];
        private int spriteScreenOffset;
        private byte idleByte;
        private byte idleByteEcm;
        private bool badLinesEnabled;
        private bool fetchMatrix;
        private bool resetRowCounter;
        private int videoCounterBase;
        private int rowCounter = 7;
        private bool displayState;

        private IntPtr window;
        private IntPtr glContext;
        private GL? gl;
        private uint frameTexture;
        private uint monitorTexture;
        private uint presentVao;
        private uint presentVbo;
        private uint presentShader;
        private int presentTextureUniform;
        private int presentOutputSizeUniform;
        private int presentEffectModeUniform;
        private const string BaseWindowTitle = "C64 Emulator";
        private string? loadedFileDisplayName;
        private bool windowTitleDirty;

        private volatile int rasterCompare;
        private volatile int currentRasterLine;
        private volatile bool isResetting;
        private volatile bool resyncPending;
        private volatile bool pausedOverlayVisible;
        private string? temporaryMessage;
        private long temporaryMessageTicks;
        private bool fullscreenViewportMode;
        private int rasterCycleInLine;
        private readonly bool[] busStealMask = new bool[CyclesPerRasterLine];
        private readonly List<RasterWriteEvent>[] rasterWriteEvents = new List<RasterWriteEvent>[PalRasterLines];
        private readonly object rasterWriteEventLock = new();

        private readonly struct RasterWriteEvent
        {
            /// <summary>Captures a VIC register transition at its raster-cycle position.</summary>
            /// <param name="cycle">The raster cycle where the write occurred.</param>
            /// <param name="address">The VIC register address that was written.</param>
            /// <param name="oldValue">The value before the write occurred.</param>
            /// <param name="newValue">The value after the write occurred.</param>
            public RasterWriteEvent(int cycle, ushort address, byte oldValue, byte newValue)
            {
                Cycle = cycle;
                Address = address;
                OldValue = oldValue;
                NewValue = newValue;
            }

            public int Cycle { get; }

            public ushort Address { get; }

            public byte OldValue { get; }

            public byte NewValue { get; }
        }

        /// <summary>Creates the SDL/VIC display pipeline connected to the emulated CPU and memory.</summary>
        /// <param name="cpu">The CPU instance connected to this component.</param>
        public Display(CPU_6510 cpu)
        {
            this.cpu = cpu;
            for (int i = 0; i < rasterWriteEvents.Length; i++)
                rasterWriteEvents[i] = new List<RasterWriteEvent>(8);
        }

        public int RasterCompare
        {
            get => rasterCompare;
            set => rasterCompare = value;
        }

        public int CurrentRasterLine => currentRasterLine;

        // I/O callbacks run at instruction start. An absolute read samples the
        // bus on its fourth cycle, and BA can stall any of the four reads.
        internal int CyclesToRegisterRead()
        {
            int cycle = rasterCycleInLine;
            int readCycle = cycle + 3;
            while (cycle <= readCycle && cycle < CyclesPerRasterLine)
            {
                if (busStealMask[cycle])
                    readCycle++;
                cycle++;
            }
            return readCycle - rasterCycleInLine;
        }

        internal int RasterLineAtRead => rasterCycleInLine + CyclesToRegisterRead() >= CyclesPerRasterLine
            ? (currentRasterLine + 1) % PalRasterLines
            : currentRasterLine;

        public bool IsResetting => isResetting;

        public bool PausedOverlayVisible
        {
            get => pausedOverlayVisible;
            set => pausedOverlayVisible = value;
        }

        /// <summary>Records a mid-line VIC register write so raster effects can be reproduced during rendering.</summary>
        /// <param name="address">The emulated address to access.</param>
        /// <param name="oldValue">The value before the write occurred.</param>
        /// <param name="newValue">The value after the write occurred.</param>
        public void RecordRasterWrite(ulong address, byte oldValue, byte newValue)
        {
            if (isResetting)
                return;

            int line = currentRasterLine;
            if (line < 0 || line >= rasterWriteEvents.Length)
                return;

            ushort vicAddress = (ushort)(address & 0xFFFF);
            int cycle = rasterCycleInLine;
            // Account for a stalled opcode fetch. Indexed stores take an
            // extra cycle, enough to move a colour split by eight pixels.
            while (cycle > 0 && cycle < CyclesPerRasterLine && busStealMask[cycle])
                cycle++;
            int writeCycle = cycle + (cpu.StoreCycle == 0 ? 3 : cpu.StoreCycle - 1);

            lock (rasterWriteEventLock)
                rasterWriteEvents[line].Add(new RasterWriteEvent(writeCycle, vicAddress, oldValue, newValue));

            if (vicAddress == 0xD011)
            {
                if (line == 0x30 && (newValue & 0x10) != 0)
                    badLinesEnabled = true;

                // RC is sampled during the first half of PAL cycle 14. A store
                // in the second half can still start matrix DMA (FLI).
                if (writeCycle <= RowCounterCycle)
                {
                    fetchMatrix = IsBadLine(line, newValue);
                    if (writeCycle < RowCounterCycle)
                        resetRowCounter = fetchMatrix;

                    int start = Math.Max(BadLineBaStart, writeCycle + 1);
                    Array.Fill(busStealMask, fetchMatrix, start, MatrixFetchEnd - start);
                }
            }

            // Sprite enable and Y can change after the line started but
            // before the VIC checks for new DMA on PAL cycle 55.
            if (writeCycle <= SpriteBaStart &&
                (vicAddress == 0xD015 || (vicAddress < 0xD010 && (vicAddress & 1) != 0)))
            {
                Array.Clear(busStealMask, SpriteBaStart, CyclesPerRasterLine - SpriteBaStart);
                MarkSpriteDma(line, cpu.memory.Memory, busStealMask);
            }

            if (vicAddress == 0xD017 && writeCycle <= 14)
            {
                // Clearing Y expansion releases a repeated row. A write on PAL
                // cycle 15 crunches it. Allow one cycle of instruction timing error.
                int released = spriteRepeatMask & oldValue & ~newValue;
                if (writeCycle >= 13)
                    spriteCrunchMask |= (byte)released;
                spriteRepeatMask &= (byte)~released;
            }

            if (vicAddress == 0xD011 && ((oldValue ^ newValue) & 0x08) != 0)
                verticalBorderOpenedThisFrame = true;
            if (vicAddress == 0xD016 && ((oldValue ^ newValue) & 0x08) != 0)
                horizontalBorderOpenedThisFrame = true;
        }

        /// <summary>Suspends raster event capture and marks the display for frame resynchronization during reset.</summary>
        public void BeginReset()
        {
            isResetting = true;
            resyncPending = true;
            rasterCompare = 0;
            ClearRasterWriteEvents();
        }

        /// <summary>Clears VIC raster and sprite latches, then resumes rendering from raster line zero.</summary>
        public void EndReset()
        {
            currentRasterLine = 0;
            rasterCycleInLine = 0;
            spriteDisplayStateLine = -1;
            horizontalBorderOpenedThisFrame = false;
            verticalBorderOpenedThisFrame = false;
            rasterCompare = 0;
            resyncPending = true;
            Array.Clear(busStealMask, 0, busStealMask.Length);
            Array.Clear(spriteDisplayActive, 0, spriteDisplayActive.Length);
            Array.Clear(spriteDisplayFrameX, 0, spriteDisplayFrameX.Length);
            Array.Clear(spriteDisplayMcBase, 0, spriteDisplayMcBase.Length);
            Array.Clear(spriteDisplayColor, 0, spriteDisplayColor.Length);
            Array.Clear(spriteDisplayXExpand, 0, spriteDisplayXExpand.Length);
            Array.Clear(spriteDisplayMulticolor, 0, spriteDisplayMulticolor.Length);
            Array.Clear(spriteDisplayPriority, 0, spriteDisplayPriority.Length);
            spriteRepeatMask = 0;
            spriteCrunchMask = 0;
            ClearRasterWriteEvents();
            ClearFramebuffers();

            badLinesEnabled = false;
            displayState = false;
            videoCounterBase = 0;
            rowCounter = 7;
            isResetting = false;
        }

        /// <summary>Clears both the VIC render buffer and the frame currently presented by SDL.</summary>
        public void ClearFramebuffers()
        {
            lock (swapLock)
            {
                Array.Clear(renderBuf, 0, renderBuf.Length);
                Array.Clear(displayBuf, 0, displayBuf.Length);
            }
        }

        /// <summary>Creates the SDL window, OpenGL context, monitor assets, shaders, and character-ROM data.</summary>
        public void Init()
        {
            if (SDL_Init(SDL_INIT_VIDEO | SDL_INIT_GAMECONTROLLER) != 0)
                throw new Exception($"SDL_Init failed: {SDL_GetError()}");

            SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_CONTEXT_MAJOR_VERSION, 3);
            SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_CONTEXT_MINOR_VERSION, 3);
            SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_CONTEXT_PROFILE_MASK,
                (int)SDL_GLprofile.SDL_GL_CONTEXT_PROFILE_CORE);
            SDL_GL_SetAttribute(SDL_GLattr.SDL_GL_DOUBLEBUFFER, 1);

            int initialW = MonitorImageW;
            int initialH = MonitorImageH;
            window = SDL_CreateWindow(
                BaseWindowTitle,
                SDL_WINDOWPOS_CENTERED, SDL_WINDOWPOS_CENTERED,
                initialW, initialH,
                SDL_WindowFlags.SDL_WINDOW_OPENGL |
                SDL_WindowFlags.SDL_WINDOW_SHOWN);
            if (window == IntPtr.Zero)
                throw new Exception($"SDL_CreateWindow failed: {SDL_GetError()}");

            SDL_EventState(SDL_EventType.SDL_DROPFILE, SDL_ENABLE);

            glContext = SDL_GL_CreateContext(window);
            if (glContext == IntPtr.Zero)
                throw new Exception($"SDL_GL_CreateContext failed: {SDL_GetError()}");

            SDL_GL_MakeCurrent(window, glContext);
            SDL_GL_SetSwapInterval(1);

            gl = GL.GetApi(name => SDL_GL_GetProcAddress(name));
            CreatePresentationObjects();

            charRom = LoadCharROM();

            windowTitleDirty = true;
            ApplyPendingWindowTitle();
        }

        /// <summary>
        /// Loads the character ROM.
        /// Prefer a char ROM provided by the memory backend (BankedROM) if available.
        /// </summary>
        private byte[] LoadCharROM()
        {
            try
            {
                var memObj = cpu.memory;
                var prop = memObj.GetType().GetProperty("CharRom");
                if (prop != null)
                {
                    var val = prop.GetValue(memObj) as byte[];
                    if (val != null && val.Length > 0)
                    {
                        return val;
                    }
                }
                return File.ReadAllBytes(Path.Combine("ROMS", "characters.bin"));
            }
            catch
            {

                return File.ReadAllBytes(Path.Combine("ROMS", "characters.bin"));
            }
        }

        /// <summary>Completes the display start hook; rendering is ready after SDL initialization.</summary>
        public void Start()
        { }

        /// <summary>Queues the loaded file name for inclusion in the SDL window title.</summary>
        /// <param name="filePath">The path of the file to load.</param>
        public void SetLoadedFileInTitle(string? filePath)
        {
            string? next = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetFileName(filePath);
            if (string.Equals(loadedFileDisplayName, next, StringComparison.Ordinal))
                return;

            loadedFileDisplayName = next;
            windowTitleDirty = true;
        }

        /// <summary>Toggles between normal monitor presentation and a fullscreen undistorted C64 viewport.</summary>
        public void ToggleFullscreenViewportMode()
        {
            if (window == IntPtr.Zero)
                return;

            fullscreenViewportMode = !fullscreenViewportMode;
            uint flags = fullscreenViewportMode
                ? (uint)SDL_WindowFlags.SDL_WINDOW_FULLSCREEN_DESKTOP
                : 0u;

            if (SDL_SetWindowFullscreen(window, flags) != 0)
            {
                fullscreenViewportMode = !fullscreenViewportMode;
                Console.Error.WriteLine($"Fullscreen toggle failed: {SDL_GetError()}");
                return;
            }

            if (!fullscreenViewportMode)
            {
                SDL_SetWindowSize(window, MonitorImageW, MonitorImageH);
                SDL_SetWindowPosition(window, SDL_WINDOWPOS_CENTERED, SDL_WINDOWPOS_CENTERED);
            }
        }

        /// <summary>Updates the SDL title only when the loaded-file label has changed.</summary>
        private void ApplyPendingWindowTitle()
        {
            if (!windowTitleDirty || window == IntPtr.Zero)
                return;

            string title = string.IsNullOrWhiteSpace(loadedFileDisplayName)
                ? BaseWindowTitle
                : BaseWindowTitle + " - " + loadedFileDisplayName;
            SDL_SetWindowTitle(window, title);
            windowTitleDirty = false;
        }

        /// <summary>Copies the latest completed VIC frame, adds transient overlays, and presents it through SDL.</summary>
        public void RedrawScreen()
        {
            ApplyPendingWindowTitle();

            lock (swapLock)
            {
                System.Buffer.BlockCopy(displayBuf, 0, presentationBuf, 0, displayBuf.Length);
            }

            if (pausedOverlayVisible)
                DrawPausedOverlay();
            DrawTemporaryMessageOverlay();

            PresentFrame();
        }

        /// <summary>Displays the powered monitor before the C64 starts producing video.</summary>
        public void ShowPoweredOffMonitor()
        {
            ApplyPendingWindowTitle();
            PresentFrame(showC64Screen: false);
        }

        /// <summary>Builds the OpenGL shaders, textures, and fullscreen quad used to present C64 video.</summary>
        private unsafe void CreatePresentationObjects()
        {
            GL glApi = gl ?? throw new InvalidOperationException("OpenGL API is not initialized.");

            string vertexShaderSource = @"
                #version 330 core
                layout (location = 0) in vec2 Position;
                layout (location = 1) in vec2 UV;
                out vec2 Frag_UV;
                void main()
                {
                    Frag_UV = UV;
                    gl_Position = vec4(Position, 0.0, 1.0);
                }
            ";

            string fragmentShaderSource = @"
                #version 330 core
                in vec2 Frag_UV;
                uniform sampler2D Texture;
                uniform vec2 OutputSize;
                uniform int EffectMode;
                layout (location = 0) out vec4 Out_Color;

                void main()
                {
                    if (EffectMode == 0)
                    {
                        Out_Color = texture(Texture, Frag_UV);
                        return;
                    }

                    vec2 centered = Frag_UV * 2.0 - 1.0;
                    float r2 = dot(centered, centered);
                    vec2 sampleUv = centered * (1.0 + 0.0300 * r2);
                    sampleUv.x = centered.x * (1.0 + 0.0150 * r2);

                    if (abs(sampleUv.x) > 1.0 || abs(sampleUv.y) > 1.0)
                    {
                        Out_Color = vec4(0.0, 0.0, 0.0, 0.0);
                        return;
                    }

                    sampleUv = sampleUv * 0.5 + 0.5;
                    vec4 color = texture(Texture, sampleUv);

                    float vignette = 1.0 - clamp(r2 * 0.12, 0.0, 0.22);
                    float scaledScreenY = sampleUv.y * OutputSize.y;
                    float scanline = 1.0 - 0.15 * step(0.5, fract(scaledScreenY * 0.5));
                    color.rgb *= vignette * scanline;

                    Out_Color = vec4(color.rgb, 1.0);
                }
            ";

            uint vertexShader = CompilePresentationShader(ShaderType.VertexShader, vertexShaderSource);
            uint fragmentShader = CompilePresentationShader(ShaderType.FragmentShader, fragmentShaderSource);

            presentShader = glApi.CreateProgram();
            glApi.AttachShader(presentShader, vertexShader);
            glApi.AttachShader(presentShader, fragmentShader);
            glApi.LinkProgram(presentShader);
            glApi.GetProgram(presentShader, ProgramPropertyARB.LinkStatus, out int linked);
            if (linked == 0)
                throw new Exception($"Presentation shader link failed: {glApi.GetProgramInfoLog(presentShader)}");

            glApi.DeleteShader(vertexShader);
            glApi.DeleteShader(fragmentShader);

            presentTextureUniform = glApi.GetUniformLocation(presentShader, "Texture");
            presentOutputSizeUniform = glApi.GetUniformLocation(presentShader, "OutputSize");
            presentEffectModeUniform = glApi.GetUniformLocation(presentShader, "EffectMode");

            frameTexture = glApi.GenTexture();
            glApi.BindTexture(TextureTarget.Texture2D, frameTexture);
            glApi.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba, FrameW, FrameH, 0, PixelFormat.Bgra, PixelType.UnsignedByte, null);
            glApi.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            glApi.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            glApi.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            glApi.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

            monitorTexture = CreateMonitorTexture();

            float[] vertices =
            [
                -1f, -1f, 0f, 1f,
                 1f, -1f, 1f, 1f,
                -1f,  1f, 0f, 0f,
                 1f,  1f, 1f, 0f,
            ];

            presentVao = glApi.GenVertexArray();
            presentVbo = glApi.GenBuffer();
            glApi.BindVertexArray(presentVao);
            glApi.BindBuffer(BufferTargetARB.ArrayBuffer, presentVbo);
            fixed (float* p = vertices)
            {
                glApi.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(vertices.Length * sizeof(float)), p, BufferUsageARB.StaticDraw);
            }

            const uint stride = 4 * sizeof(float);
            glApi.EnableVertexAttribArray(0);
            glApi.VertexAttribPointer(0, 2, VertexAttribPointerType.Float, false, stride, (void*)0);
            glApi.EnableVertexAttribArray(1);
            glApi.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, stride, (void*)(2 * sizeof(float)));

            glApi.BindVertexArray(0);
        }

        /// <summary>Compiles one OpenGL presentation shader and reports the driver log on failure.</summary>
        /// <param name="type">The OpenGL shader or PNG chunk type.</param>
        /// <param name="source">The shader source code to compile.</param>
        private uint CompilePresentationShader(ShaderType type, string source)
        {
            GL glApi = gl ?? throw new InvalidOperationException("OpenGL API is not initialized.");
            uint shader = glApi.CreateShader(type);
            glApi.ShaderSource(shader, source);
            glApi.CompileShader(shader);
            glApi.GetShader(shader, ShaderParameterName.CompileStatus, out int compiled);
            if (compiled == 0)
                throw new Exception($"Presentation shader compilation failed: {glApi.GetShaderInfoLog(shader)}");

            return shader;
        }

        /// <summary>Loads the monitor artwork into an OpenGL texture for the normal presentation mode.</summary>
        private unsafe uint CreateMonitorTexture()
        {
            GL glApi = gl ?? throw new InvalidOperationException("OpenGL API is not initialized.");
            byte[] pixels = LoadPngBgra(FindDisplayAsset("monitor_old.png"), out int width, out int height);

            uint texture = glApi.GenTexture();
            glApi.BindTexture(TextureTarget.Texture2D, texture);
            fixed (byte* p = pixels)
            {
                glApi.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba, (uint)width, (uint)height, 0, PixelFormat.Bgra, PixelType.UnsignedByte, p);
            }

            glApi.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            glApi.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            glApi.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            glApi.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
            return texture;
        }

        /// <summary>Locates a packaged display asset from source-tree or application output paths.</summary>
        /// <param name="fileName">The asset or file name to locate.</param>
        private static string FindDisplayAsset(string fileName)
        {
            string[] candidates =
            [
                Path.Combine(Environment.CurrentDirectory, "Display", fileName),
                Path.Combine(AppContext.BaseDirectory, "Display", fileName),
                Path.Combine(Environment.CurrentDirectory, "C64", "Display", fileName),
            ];

            return candidates.FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException($"Display asset not found: {fileName}");
        }

        /// <summary>Decodes the monitor PNG into the BGRA byte order expected by OpenGL uploads.</summary>
        /// <param name="path">The path of the file to use.</param>
        /// <param name="width">The width in pixels.</param>
        /// <param name="height">The height in pixels.</param>
        private static byte[] LoadPngBgra(string path, out int width, out int height)
        {
            byte[] file = File.ReadAllBytes(path);
            ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
            if (file.Length < signature.Length || !file.AsSpan(0, signature.Length).SequenceEqual(signature))
                throw new InvalidDataException("Monitor background must be a PNG file.");

            width = 0;
            height = 0;
            int bitDepth = 0;
            int colorType = 0;
            using var idat = new MemoryStream();

            int offset = 8;
            while (offset + 12 <= file.Length)
            {
                int length = (int)ReadUInt32BigEndian(file, offset);
                offset += 4;
                string type = System.Text.Encoding.ASCII.GetString(file, offset, 4);
                offset += 4;

                if (offset + length + 4 > file.Length)
                    throw new InvalidDataException("PNG chunk extends past end of file.");

                if (type == "IHDR")
                {
                    width = (int)ReadUInt32BigEndian(file, offset);
                    height = (int)ReadUInt32BigEndian(file, offset + 4);
                    bitDepth = file[offset + 8];
                    colorType = file[offset + 9];
                    if (file[offset + 10] != 0 || file[offset + 11] != 0 || file[offset + 12] != 0)
                        throw new InvalidDataException("Unsupported PNG compression, filter, or interlace method.");
                }
                else if (type == "IDAT")
                {
                    idat.Write(file, offset, length);
                }
                else if (type == "IEND")
                {
                    break;
                }

                offset += length + 4;
            }

            if (width <= 0 || height <= 0 || bitDepth != 8 || colorType != 6)
                throw new InvalidDataException("Monitor background PNG must be 8-bit RGBA.");

            idat.Position = 0;
            byte[] inflated;
            using (var raw = new MemoryStream())
            {
                using (var zlib = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true))
                    zlib.CopyTo(raw);
                inflated = raw.ToArray();
            }

            int stride = width * 4;
            int rowWithFilter = stride + 1;
            if (inflated.Length < height * rowWithFilter)
                throw new InvalidDataException("PNG image data is shorter than expected.");

            byte[] rgba = new byte[height * stride];
            byte[] previous = new byte[stride];
            byte[] current = new byte[stride];
            int source = 0;

            for (int y = 0; y < height; y++)
            {
                int filter = inflated[source++];
                Array.Copy(inflated, source, current, 0, stride);
                source += stride;
                UnfilterPngRow(current, previous, filter, bytesPerPixel: 4);
                Array.Copy(current, 0, rgba, y * stride, stride);
                (previous, current) = (current, previous);
            }

            byte[] bgra = new byte[rgba.Length];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                bgra[i] = rgba[i + 2];
                bgra[i + 1] = rgba[i + 1];
                bgra[i + 2] = rgba[i];
                bgra[i + 3] = rgba[i + 3];
            }

            return bgra;
        }

        /// <summary>Applies PNG row unfiltering for one decoded image row.</summary>
        /// <param name="row">The matrix row or image row to process.</param>
        /// <param name="previous">The previous value before the update.</param>
        /// <param name="filter">The PNG row filter type to reverse.</param>
        /// <param name="bytesPerPixel">The bytes per pixel value used by the operation.</param>
        private static void UnfilterPngRow(byte[] row, byte[] previous, int filter, int bytesPerPixel)
        {
            for (int i = 0; i < row.Length; i++)
            {
                int left = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0;
                int up = previous[i];
                int upLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : 0;

                int add = filter switch
                {
                    0 => 0,
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => PaethPredictor(left, up, upLeft),
                    _ => throw new InvalidDataException($"Unsupported PNG filter type {filter}."),
                };

                row[i] = (byte)(row[i] + add);
            }
        }

        /// <summary>Selects the neighboring byte closest to the PNG Paeth linear prediction.</summary>
        /// <param name="left">The reconstructed byte immediately to the left.</param>
        /// <param name="up">The reconstructed byte from the previous row.</param>
        /// <param name="upLeft">The up left value used by the operation.</param>
        private static int PaethPredictor(int left, int up, int upLeft)
        {
            int p = left + up - upLeft;
            int pa = Math.Abs(p - left);
            int pb = Math.Abs(p - up);
            int pc = Math.Abs(p - upLeft);

            if (pa <= pb && pa <= pc) return left;
            return pb <= pc ? up : upLeft;
        }

        /// <summary>Composites the C64 framebuffer into the monitor artwork or fullscreen viewport and swaps the SDL window.</summary>
        private unsafe void PresentFrame(bool showC64Screen = true)
        {
            GL glApi = gl ?? throw new InvalidOperationException("OpenGL API is not initialized.");

            SDL_GL_MakeCurrent(window, glContext);
            SDL_GetWindowSize(window, out int windowW, out int windowH);

            if (showC64Screen)
            {
                fixed (byte* p = presentationBuf)
                {
                    glApi.BindTexture(TextureTarget.Texture2D, frameTexture);
                    glApi.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, FrameW, FrameH, PixelFormat.Bgra, PixelType.UnsignedByte, p);
                }
            }

            glApi.Viewport(0, 0, (uint)Math.Max(1, windowW), (uint)Math.Max(1, windowH));
            glApi.Disable(EnableCap.Blend);
            glApi.ClearColor(0f, 0f, 0f, 1f);
            glApi.Clear((uint)ClearBufferMask.ColorBufferBit);

            if (fullscreenViewportMode)
            {
                if (showC64Screen)
                {
                    (int vx, int vy, int vw, int vh) = CalculateFrameViewport(windowW, windowH);
                    DrawPresentationQuad(frameTexture, vx, vy, vw, vh, effectMode: 0);
                }

                SDL_GL_SwapWindow(window);
                return;
            }

            (int mx, int my, int mw, int mh) = CalculateMonitorViewport(windowW, windowH);

            double scaleX = mw / (double)MonitorImageW;
            double scaleY = mh / (double)MonitorImageH;
            double screenW = MonitorScreenW * scaleX * MonitorScreenOverscan;
            double screenH = MonitorScreenH * scaleY * MonitorScreenOverscan;
            double screenCenterX = mx + (MonitorScreenX + MonitorScreenW * 0.5) * scaleX;
            double screenCenterY = my + (MonitorImageH - MonitorScreenY - MonitorScreenH * 0.5) * scaleY;
            int sx = (int)Math.Round(screenCenterX - screenW * 0.5);
            int sy = (int)Math.Round(screenCenterY - screenH * 0.5);
            int sw = (int)Math.Round(screenW);
            int sh = (int)Math.Round(screenH);
            if (showC64Screen)
                DrawPresentationQuad(frameTexture, sx, sy, sw, sh, effectMode: 1);
            DrawPresentationQuad(monitorTexture, mx, my, mw, mh, effectMode: 0);
            SDL_GL_SwapWindow(window);
        }

        /// <summary>Draws one OpenGL textured quad at the requested viewport with the selected CRT effect.</summary>
        /// <param name="texture">The OpenGL texture to present.</param>
        /// <param name="x">The X coordinate in pixels.</param>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="w">The width in pixels.</param>
        /// <param name="h">The height in pixels.</param>
        /// <param name="effectMode">The effect mode value used by the operation.</param>
        private void DrawPresentationQuad(uint texture, int x, int y, int w, int h, int effectMode)
        {
            GL glApi = gl ?? throw new InvalidOperationException("OpenGL API is not initialized.");

            glApi.Viewport(x, y, (uint)Math.Max(1, w), (uint)Math.Max(1, h));
            glApi.Enable(EnableCap.Blend);
            glApi.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);

            glApi.UseProgram(presentShader);
            glApi.Uniform1(presentTextureUniform, 0);
            glApi.Uniform2(presentOutputSizeUniform, (float)w, (float)h);
            glApi.Uniform1(presentEffectModeUniform, effectMode);
            glApi.ActiveTexture(TextureUnit.Texture0);
            glApi.BindTexture(TextureTarget.Texture2D, texture);
            glApi.BindVertexArray(presentVao);
            glApi.DrawArrays(PrimitiveType.TriangleStrip, 0, 4);
            glApi.BindVertexArray(0);
        }

        /// <summary>Draws the pause overlay text into the presentation buffer.</summary>
        /// <param name="windowW">The window width in pixels.</param>
        /// <param name="windowH">The window height in pixels.</param>
        private static (int X, int Y, int W, int H) CalculateMonitorViewport(int windowW, int windowH)
        {
            if (windowW <= 0 || windowH <= 0)
                return (0, 0, 1, 1);

            double frameAspect = MonitorImageW / (double)MonitorImageH;
            int w = windowW;
            int h = (int)Math.Round(w / frameAspect);
            if (h > windowH)
            {
                h = windowH;
                w = (int)Math.Round(h * frameAspect);
            }

            return ((windowW - w) / 2, (windowH - h) / 2, Math.Max(1, w), Math.Max(1, h));
        }

        /// <summary>Calculates the aspect-fit viewport for the raw C64 framebuffer.</summary>
        /// <param name="windowW">The window width in pixels.</param>
        /// <param name="windowH">The window height in pixels.</param>
        private static (int X, int Y, int W, int H) CalculateFrameViewport(int windowW, int windowH)
        {
            if (windowW <= 0 || windowH <= 0)
                return (0, 0, 1, 1);

            double frameAspect = FrameW / (double)FrameH;
            int w = windowW;
            int h = (int)Math.Round(w / frameAspect);
            if (h > windowH)
            {
                h = windowH;
                w = (int)Math.Round(h * frameAspect);
            }

            return ((windowW - w) / 2, (windowH - h) / 2, Math.Max(1, w), Math.Max(1, h));
        }

        /// <summary>Copies the current frame and draws the centered pause indicator over it.</summary>
        private void DrawPausedOverlay()
        {
            BlendRect(0, 0, FrameW, FrameH, 0, 0, 0, 90);

            DrawBlockTextCentered("PAUSED", 1);
        }

        /// <summary>Shows a centered status message for a short duration.</summary>
        /// <param name="text">The text to write.</param>
        /// <param name="durationMs">The duration in milliseconds.</param>
        public void ShowTemporaryMessage(string text, int durationMs)
        {
            temporaryMessage = text;
            long durationTicks = durationMs * Stopwatch.Frequency / 1000L;
            Interlocked.Exchange(ref temporaryMessageTicks, Stopwatch.GetTimestamp() + durationTicks);
        }

        /// <summary>Draws the active temporary status message while it has time remaining.</summary>
        private void DrawTemporaryMessageOverlay()
        {
            long expires = Interlocked.Read(ref temporaryMessageTicks);
            if (expires == 0 || Stopwatch.GetTimestamp() > expires)
                return;

            string? text = temporaryMessage;
            if (string.IsNullOrWhiteSpace(text))
                return;

            DrawBlockTextCentered(text, 1);
        }

        /// <summary>Rasterizes centered overlay text with the built-in block glyph set.</summary>
        /// <param name="text">The text to write.</param>
        /// <param name="scale">The integer pixel scale used for block text.</param>
        private void DrawBlockTextCentered(string text, int scale)
        {
            const int glyphW = 5;
            const int glyphH = 7;
            const int spacing = 1;

            int textW = text.Length * glyphW + Math.Max(0, text.Length - 1) * spacing;
            int originX = (FrameW - textW * scale) / 2;
            int originY = (FrameH - glyphH * scale) / 2;

            for (int i = 0; i < text.Length; i++)
            {
                byte[] glyph = GetBlockGlyph(text[i]);
                int glyphX = originX + i * (glyphW + spacing) * scale;

                for (int y = 0; y < glyphH; y++)
                {
                    byte row = glyph[y];
                    for (int x = 0; x < glyphW; x++)
                    {
                        if ((row & (1 << (glyphW - 1 - x))) == 0)
                            continue;

                        BlendRect(glyphX + x * scale, originY + y * scale, scale, scale, 235, 235, 235, 175);
                    }
                }
            }
        }

        /// <summary>Returns the five-row bitmap used to draw an overlay character.</summary>
        /// <param name="ch">The character to convert or write.</param>
        private static byte[] GetBlockGlyph(char ch)
        {
            return char.ToUpperInvariant(ch) switch
            {
                '0' => [0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E],
                '1' => [0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E],
                '2' => [0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F],
                '3' => [0x1E, 0x01, 0x01, 0x0E, 0x01, 0x01, 0x1E],
                '4' => [0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02],
                '5' => [0x1F, 0x10, 0x10, 0x1E, 0x01, 0x01, 0x1E],
                '6' => [0x0E, 0x10, 0x10, 0x1E, 0x11, 0x11, 0x0E],
                '7' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08],
                '8' => [0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E],
                '9' => [0x0E, 0x11, 0x11, 0x0F, 0x01, 0x01, 0x0E],
                'A' => [0x0E, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
                'B' => [0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E],
                'C' => [0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E],
                'D' => [0x1E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x1E],
                'E' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F],
                'F' => [0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10],
                'G' => [0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0E],
                'H' => [0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11],
                'I' => [0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E],
                'J' => [0x01, 0x01, 0x01, 0x01, 0x11, 0x11, 0x0E],
                'K' => [0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11],
                'L' => [0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F],
                'M' => [0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11],
                'N' => [0x11, 0x19, 0x15, 0x13, 0x11, 0x11, 0x11],
                'O' => [0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
                'P' => [0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10],
                'Q' => [0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D],
                'R' => [0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11],
                'S' => [0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E],
                'T' => [0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04],
                'U' => [0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E],
                'V' => [0x11, 0x11, 0x11, 0x11, 0x0A, 0x0A, 0x04],
                'W' => [0x11, 0x11, 0x11, 0x15, 0x15, 0x15, 0x0A],
                'X' => [0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11],
                'Y' => [0x11, 0x11, 0x0A, 0x04, 0x04, 0x04, 0x04],
                'Z' => [0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F],
                ' ' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00],
                '!' => [0x04, 0x04, 0x04, 0x04, 0x04, 0x00, 0x04],
                '"' => [0x0A, 0x0A, 0x0A, 0x00, 0x00, 0x00, 0x00],
                '#' => [0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A],
                '$' => [0x04, 0x0F, 0x14, 0x0E, 0x05, 0x1E, 0x04],
                '%' => [0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03],
                '&' => [0x0C, 0x12, 0x14, 0x08, 0x15, 0x12, 0x0D],
                '\'' => [0x04, 0x04, 0x08, 0x00, 0x00, 0x00, 0x00],
                '(' => [0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02],
                ')' => [0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08],
                '*' => [0x00, 0x04, 0x15, 0x0E, 0x15, 0x04, 0x00],
                '+' => [0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00],
                ',' => [0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x08],
                '-' => [0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00],
                '.' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C],
                '/' => [0x01, 0x02, 0x02, 0x04, 0x08, 0x08, 0x10],
                ':' => [0x00, 0x0C, 0x0C, 0x00, 0x0C, 0x0C, 0x00],
                ';' => [0x00, 0x0C, 0x0C, 0x00, 0x04, 0x04, 0x08],
                '<' => [0x02, 0x04, 0x08, 0x10, 0x08, 0x04, 0x02],
                '=' => [0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00],
                '>' => [0x08, 0x04, 0x02, 0x01, 0x02, 0x04, 0x08],
                '?' => [0x0E, 0x11, 0x01, 0x02, 0x04, 0x00, 0x04],
                '@' => [0x0E, 0x11, 0x17, 0x15, 0x17, 0x10, 0x0E],
                '[' => [0x0E, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0E],
                '\\' => [0x10, 0x08, 0x08, 0x04, 0x02, 0x02, 0x01],
                ']' => [0x0E, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0E],
                '^' => [0x04, 0x0A, 0x11, 0x00, 0x00, 0x00, 0x00],
                '_' => [0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F],
                '`' => [0x08, 0x04, 0x02, 0x00, 0x00, 0x00, 0x00],
                '{' => [0x02, 0x04, 0x04, 0x08, 0x04, 0x04, 0x02],
                '|' => [0x04, 0x04, 0x04, 0x00, 0x04, 0x04, 0x04],
                '}' => [0x08, 0x04, 0x04, 0x02, 0x04, 0x04, 0x08],
                '~' => [0x00, 0x00, 0x08, 0x15, 0x02, 0x00, 0x00],
                _ => [0x0E, 0x11, 0x01, 0x02, 0x04, 0x00, 0x04],
            };
        }

        /// <summary>Alpha-blends a solid rectangle into the presentation buffer.</summary>
        /// <param name="x">The X coordinate in pixels.</param>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="w">The width in pixels.</param>
        /// <param name="h">The height in pixels.</param>
        /// <param name="r">The red channel value.</param>
        /// <param name="g">The green channel value.</param>
        /// <param name="b">The blue channel value.</param>
        /// <param name="a">The alpha channel value.</param>
        private void BlendRect(int x, int y, int w, int h, byte r, byte g, byte b, byte a)
        {
            int x0 = Math.Clamp(x, 0, FrameW);
            int y0 = Math.Clamp(y, 0, FrameH);
            int x1 = Math.Clamp(x + w, 0, FrameW);
            int y1 = Math.Clamp(y + h, 0, FrameH);

            for (int py = y0; py < y1; py++)
                for (int px = x0; px < x1; px++)
                    BlendPixel(px, py, r, g, b, a);
        }

        /// <summary>Alpha-blends one clipped BGRA pixel into the presentation buffer.</summary>
        /// <param name="x">The X coordinate in pixels.</param>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="r">The red channel value.</param>
        /// <param name="g">The green channel value.</param>
        /// <param name="b">The blue channel value.</param>
        /// <param name="a">The alpha channel value.</param>
        private void BlendPixel(int x, int y, byte r, byte g, byte b, byte a)
        {
            if (x < 0 || x >= FrameW || y < 0 || y >= FrameH)
                return;

            int p = (y * FrameW + x) * 4;
            int invA = 255 - a;
            presentationBuf[p] = (byte)((b * a + presentationBuf[p] * invA) / 255);
            presentationBuf[p + 1] = (byte)((g * a + presentationBuf[p + 1] * invA) / 255);
            presentationBuf[p + 2] = (byte)((r * a + presentationBuf[p + 2] * invA) / 255);
            presentationBuf[p + 3] = 0xFF;
        }

        /// <summary>Deletes OpenGL resources and destroys the SDL context and window.</summary>
        public void Dispose()
        {
            if (gl is not null)
            {
                if (presentVao != 0) { gl.DeleteVertexArray(presentVao); presentVao = 0; }
                if (presentVbo != 0) { gl.DeleteBuffer(presentVbo); presentVbo = 0; }
                if (frameTexture != 0) { gl.DeleteTexture(frameTexture); frameTexture = 0; }
                if (monitorTexture != 0) { gl.DeleteTexture(monitorTexture); monitorTexture = 0; }
                if (presentShader != 0) { gl.DeleteProgram(presentShader); presentShader = 0; }
            }

            if (glContext != IntPtr.Zero) { SDL_GL_DeleteContext(glContext); glContext = IntPtr.Zero; }
            if (window != IntPtr.Zero) { SDL_DestroyWindow(window); window = IntPtr.Zero; }
        }

        /// <summary>
        /// Advances the raster through the requested CPU cycles and any intervening VIC stalls.
        /// </summary>
        /// <param name="cycles">The number of emulated CPU cycles to advance.</param>
        /// <param name="accountBusSteal">False when the CPU is already stalled by the REU.</param>
        public uint StepCycles(uint cycles, bool accountBusSteal)
        {
            if (cycles == 0 || isResetting)
                return 0;

            if (resyncPending)
            {
                currentRasterLine = 0;
                rasterCycleInLine = 0;
                resyncPending = false;
                Array.Clear(busStealMask, 0, busStealMask.Length);
            }

            byte[] mem = cpu.memory.Memory;
            uint stolen = 0;
            while (cycles > 0)
            {
                if (rasterCycleInLine == 0)
                {
                    ClearRasterWriteEventsForLine(currentRasterLine);
                    UpdateSpriteDisplayStateForLine(currentRasterLine, mem);
                    if (currentRasterLine == 0x30)
                        badLinesEnabled = (mem[0xD011] & 0x10) != 0;
                    BuildLineBusStealMask(currentRasterLine, mem, busStealMask);
                }

                // The 6510 polls IRQ before the final cycle of an instruction.
                // A raster match on that last cycle must wait one more instruction.
                if (rasterCycleInLine <= 1 && rasterCycleInLine + cycles > 1)
                    RaiseRasterIrqForLine(currentRasterLine, mem);

                int toBoundary = CyclesPerRasterLine - rasterCycleInLine;
                int step = (int)Math.Min(cycles, (uint)toBoundary);
                cycles -= (uint)step;

                if (accountBusSteal)
                {
                    int start = rasterCycleInLine;
                    int end = start + step;
                    for (int c = start; c < end; c++)
                    {
                        if (!busStealMask[c]) continue;

                        // BA stalls reads. A store already on its final cycle
                        // completes during the warning before the VIC takes AEC.
                        if (cpu.StoreCycle != 0 && c == end - 1 && cycles == 0)
                            continue;

                        // A stolen cycle advances the raster but leaves a CPU cycle to run.
                        stolen++;
                        cycles++;
                    }
                }

                // VC and RC are set up on PAL cycle 14, once per line even if a
                // later register change causes the renderer to repaint it.
                if (rasterCycleInLine <= RowCounterCycle && rasterCycleInLine + step > RowCounterCycle)
                {
                    BeginGraphicsLine(currentRasterLine, mem);
                    ProcessRasterLine(currentRasterLine, mem);
                }

                rasterCycleInLine += step;

                if (rasterCycleInLine >= CyclesPerRasterLine)
                {
                    rasterCycleInLine = 0;
                    int nextLine = currentRasterLine + 1;
                    if (nextLine >= PalRasterLines)
                    {
                        nextLine = 0;
                        horizontalBorderOpenedThisFrame = false;
                        verticalBorderOpenedThisFrame = false;
                        lock (swapLock)
                        {
                            (renderBuf, displayBuf) = (displayBuf, renderBuf);
                        }
                    }

                    currentRasterLine = nextLine;
                }
            }

            return stolen;
        }

        /// <summary>Marks VIC-II bad-line and sprite DMA cycles that steal the bus from the 6510.</summary>
        /// <param name="line">The raster line to process.</param>
        /// <param name="mem">The emulated memory buffer to inspect or update.</param>
        /// <param name="mask">The bus-steal mask to populate.</param>
        private void BuildLineBusStealMask(int line, byte[] mem, bool[] mask)
        {
            Array.Clear(mask, 0, mask.Length);

            fetchMatrix = IsBadLine(line, mem[0xD011]);
            resetRowCounter = fetchMatrix;
            if (fetchMatrix)
            {
                // PAL BA goes low on cycle 12, three cycles before the 40 matrix
                // fetches (15-54). Approximate the whole interval as a read stall
                // since the 6510 runs a complete instruction at a time.
                Array.Fill(mask, true, BadLineBaStart, MatrixFetchEnd - BadLineBaStart);
            }

            MarkSpriteDma(line, mem, mask);
        }

        private void MarkSpriteDma(int line, byte[] mem, bool[] mask)
        {
            // Each sprite needs two CPU bus phases, preceded by three cycles
            // of BA warning. Adjacent sprites share the warning interval.
            // Sprite 0 starts fetching at PAL cycle 58. Later slots wrap.
            for (int s = 0; s < 8; s++)
            {
                bool starts = (mem[0xD015] & (1 << s)) != 0 && mem[0xD001 + 2 * s] == (line & 0xFF);
                // A multiplexer can set the next Y while this sprite is still being fetched.
                bool repeatRow = (spriteRepeatMask & (1 << s)) != 0;
                bool continues = spriteDisplayActive[s] && (spriteDisplayMcBase[s] != 60 || repeatRow);
                if (!starts && !spriteDisplayActive[s])
                    continue;
                int first = SpriteBaStart + 2 * s;
                for (int c = first; c < first + 5; c++)
                {
                    if (c < CyclesPerRasterLine)
                        mask[c] |= starts || continues;
                    else
                        mask[c - CyclesPerRasterLine] |= spriteDisplayActive[s];
                }
            }
        }

        private bool IsBadLine(int line, byte d011) =>
            badLinesEnabled && line >= 0x30 && line <= 0xF7 && (line & 7) == (d011 & 7);

        private void BeginGraphicsLine(int line, byte[] mem)
        {
            if (line == 0)
            {
                videoCounterBase = 0;
                displayState = false;
            }

            if (displayState && rowCounter == 7)
            {
                videoCounterBase = (videoCounterBase + 40) & 0x3FF;
                displayState = false;
            }
            else if (displayState)
                rowCounter++;

            // Keep the idle pattern stable across repaints. Late CPU writes
            // can already be preparing the following line's ghost byte.
            if (!displayState && !fetchMatrix && line < VisibleTop)
            {
                int idleBank = GetVicBankBase(mem[0xDD00], mem[0xDD02]);
                idleByte = cpu.memory.ReadVicByte((ulong)(idleBank + 0x3FFF));
                idleByteEcm = cpu.memory.ReadVicByte((ulong)(idleBank + 0x39FF));
            }

            if (!fetchMatrix)
                return;

            // A bad line reloads the 40 character/colour pairs. Subsequent
            // lines still fetch glyphs or bitmap data from the live VIC bank.
            displayState = true;
            if (resetRowCounter)
                rowCounter = 0;

            int bank = GetVicBankBase(mem[0xDD00], mem[0xDD02]);
            int screenAddr = bank + ((mem[0xD018] & 0xF0) << 6);
            for (int col = 0; col < 40; col++)
            {
                int vc = (videoCounterBase + col) & 0x3FF;
                cachedScreenRow[col] = cpu.memory.ReadVicByte((ulong)(screenAddr + vc));
                cachedColorRow[col] = mem[0xD800 + vc];
            }
        }

        /// <summary>Refreshes the current raster line from memory.</summary>
        public void RefreshCurrentRasterLine()
        {
            if (isResetting || rasterCycleInLine <= RowCounterCycle)
                return;

            ProcessRasterLine(currentRasterLine, cpu.memory.Memory);
        }

        /// <summary>Discards all captured mid-frame VIC register writes.</summary>
        private void ClearRasterWriteEvents()
        {
            lock (rasterWriteEventLock)
            {
                for (int i = 0; i < rasterWriteEvents.Length; i++)
                    rasterWriteEvents[i].Clear();
            }
        }

        /// <summary>Discards captured VIC register writes for one raster line.</summary>
        /// <param name="line">The raster line to process.</param>
        private void ClearRasterWriteEventsForLine(int line)
        {
            if (line < 0 || line >= rasterWriteEvents.Length)
                return;

            lock (rasterWriteEventLock)
                rasterWriteEvents[line].Clear();
        }

        /// <summary>Reconstructs a VIC register value at the start of a raster line from captured writes.</summary>
        /// <param name="line">The raster line to process.</param>
        /// <param name="address">The emulated address to access.</param>
        /// <param name="fallback">The fallback value to return when no device handles the read.</param>
        private byte GetRasterLineStartValue(int line, int address, byte fallback)
        {
            if (line < 0 || line >= rasterWriteEvents.Length)
                return fallback;

            ushort vicAddress = (ushort)address;
            lock (rasterWriteEventLock)
            {
                List<RasterWriteEvent> events = rasterWriteEvents[line];
                for (int i = 0; i < events.Count; i++)
                {
                    RasterWriteEvent evt = events[i];
                    if (evt.Address != vicAddress)
                        continue;

                    if (RasterCycleToFrameX(evt.Cycle) > FramePlayfieldX)
                        return evt.OldValue;
                }
            }

            return fallback;
        }

        /// <summary>Sets the VIC raster interrupt latch when the current line matches $D011/$D012.</summary>
        /// <param name="line">The raster line to process.</param>
        /// <param name="mem">The emulated memory buffer to inspect or update.</param>
        private void RaiseRasterIrqForLine(int line, byte[] mem)
        {
            if (line == rasterCompare)
            {
                bool rasterIrqEnabled = (mem[0xD01A] & 0x01) != 0;
                if (rasterIrqEnabled)
                {
                    mem[0xD019] = (byte)(mem[0xD019] | 0x81);
                    cpu.SetIrqLine(true);
                }
            }
        }

        /// <summary>
        /// Builds one raster line by applying pending register writes, border state, visible-mode rendering, sprites, and raster IRQ checks.
        /// </summary>
        /// <param name="line">The raster line to process.</param>
        /// <param name="mem">The emulated memory buffer to inspect or update.</param>
        private void ProcessRasterLine(int line, byte[] mem)
        {
            if (line < FrameFirstRasterLine || line > FrameLastRasterLine)
                return;

            int frameY = line - FrameFirstRasterLine;
            FillFrameLineWithBorderEvents(frameY, line, 0, FrameW - 1, (byte)(mem[0xD020] & 0x0F));

            byte d011 = GetRasterLineStartValue(line, 0xD011, mem[0xD011]);
            byte d016 = GetRasterLineStartValue(line, 0xD016, mem[0xD016]);
            byte d018 = GetRasterLineStartValue(line, 0xD018, mem[0xD018]);
            byte bg0 = (byte)(GetRasterLineStartValue(line, 0xD021, mem[0xD021]) & 0x0F);
            byte bg1 = (byte)(GetRasterLineStartValue(line, 0xD022, mem[0xD022]) & 0x0F);
            byte bg2 = (byte)(GetRasterLineStartValue(line, 0xD023, mem[0xD023]) & 0x0F);
            byte bg3 = (byte)(GetRasterLineStartValue(line, 0xD024, mem[0xD024]) & 0x0F);
            byte dd00 = mem[0xDD00];
            byte dd02 = mem[0xDD02];
            int playY = line - VisibleTop;
            int bank = GetVicBankBase(dd00, dd02);

            int spritePtrBase = bank + spriteScreenOffset + 0x03F8;
            for (int i = 0; i < 8; i++)
                spritePointers[i] = cpu.memory.ReadVicByte((ulong)(spritePtrBase + i));

            RenderScanline(frameY, playY, d011, d016, d018, bg0, bg1, bg2, bg3, bank);
        }

        private void RenderIdleLine(int frameY, int line, byte d011, byte d016, byte bg)
        {
            // Above the first bad line the VIC repeats one byte across the
            // open border. ECM masks address bits 9 and 10 ($3FFF -> $39FF).
            int scroll = d016 & 7;
            int x = 0;
            int p = (frameY * FrameW + FramePlayfieldX) * 4;
            lock (rasterWriteEventLock)
            {
                var events = rasterWriteEvents[line];
                for (int i = 0; i <= events.Count && x < ScreenW; i++)
                {
                    int end = ScreenW;
                    if (i < events.Count)
                    {
                        var evt = events[i];
                        if (evt.Address != 0xD011 && evt.Address != 0xD021)
                            continue;

                        // Mode changes pass through the graphics pipeline and
                        // X scroll. Background colour changes lag by one dot.
                        int delay = evt.Address == 0xD011 ? 16 + scroll : 1;
                        end = Math.Min(ScreenW, RasterCycleToFrameX(evt.Cycle) - FramePlayfieldX + delay);
                    }

                    byte bits = (d011 & 0x40) != 0 ? idleByteEcm : idleByte;
                    int background = C64Palette[(d011 & 0x60) == 0x60 ? 0 : bg];
                    while (x < end)
                    {
                        bool on = (bits & (0x80 >> ((x - scroll) & 7))) != 0;
                        int c = on ? C64Palette[0] : background;
                        renderBuf[p] = (byte)c;
                        renderBuf[p + 1] = (byte)(c >> 8);
                        renderBuf[p + 2] = (byte)(c >> 16);
                        renderBuf[p + 3] = 0xFF;
                        fgLine[x++] = on;
                        p += 4;
                    }

                    if (i == events.Count) break;
                    if (events[i].Address == 0xD011)
                        d011 = events[i].NewValue;
                    else
                        bg = (byte)(events[i].NewValue & 0x0F);
                }
            }
        }

        private void RenderScanline(int frameY, int playY, byte d011, byte d016, byte d018, byte bg0, byte bg1, byte bg2, byte bg3, int bank)
        {
            int charAddr = bank + ((d018 >> 1) & 0x07) * 0x800;

            bool screenOn = (d011 & 0x10) != 0;
            bool bmm = (d011 & 0x20) != 0;
            bool ecm = (d011 & 0x40) != 0;
            bool mcm = (d016 & 0x10) != 0;
            bool invalidMode = ecm && (bmm || mcm);

            Array.Clear(fgLine, 0, fgLine.Length);
            Array.Clear(spriteLine, 0, spriteLine.Length);

            int rasterLine = frameY + FrameFirstRasterLine;
            bool verticalBorderOpen = verticalBorderOpenedThisFrame || IsVerticalBorderOpenForLine(rasterLine, playY, d011);
            if (!displayState && playY < 0 && verticalBorderOpen)
                RenderIdleLine(frameY, rasterLine, d011, d016, bg0);
            else if (!screenOn || !displayState)
            {
                bool inPlayfieldY = playY >= 0 && playY < ScreenH;
                if (screenOn && inPlayfieldY)
                    FillLineSolid(frameY, bg0);
                else
                    FillLineRangeWithBorderEvents(frameY, 0, ScreenW - 1, (byte)(cpu.memory.Memory[0xD020] & 0x0F));
            }
            else if (invalidMode)
                FillLineSolid(frameY, 0);
            else if (bmm)
                RenderLineBitmap(frameY, bank + ((d018 & 8) << 10), bg0, d016);
            else
            {
                if (ecm)
                    RenderLineExtendedBgText(frameY, charAddr, bg0, bg1, bg2, bg3, bank, cachedColorRow, cachedScreenRow, rowCounter);
                else if (mcm)
                    RenderLineMulticolorText(frameY, charAddr, bg0, bg1, bg2, bank, cachedColorRow, cachedScreenRow, rowCounter);
                else
                    RenderLineStandardText(frameY, charAddr, bg0, bank, cachedColorRow, cachedScreenRow, rowCounter);

                int scroll = d016 & 7;
                if (scroll != 0)
                {
                    int start = (frameY * FrameW + FramePlayfieldX) * 4;
                    Array.Copy(renderBuf, start, renderBuf, start + scroll * 4, (ScreenW - scroll) * 4);
                    Array.Copy(fgLine, 0, fgLine, scroll, ScreenW - scroll);
                    Array.Clear(fgLine, 0, scroll);
                    FillFrameLineRange(frameY, FramePlayfieldX, FramePlayfieldX + scroll - 1, C64Palette[bg0]);
                }
            }

            bool horizontalBorderOpen = horizontalBorderOpenedThisFrame || HasRasterBitChange(rasterLine, 0xD016, 0x08);

            ApplyOuterBorders(frameY, horizontalBorderOpen);
            ApplyInnerBorders(frameY, playY, d011, d016, horizontalBorderOpen, verticalBorderOpen);

            RenderSpritesScanline(frameY, d011, d016, horizontalBorderOpen, verticalBorderOpen, bank, spritePointers);
        }

        /// <summary>Derives the VIC-II 16 KiB bank base from the active-low CIA2 port bits.</summary>
        /// <param name="dd00">The CIA2 port A data latch value.</param>
        /// <param name="dd02">The CIA2 port A data direction register value.</param>
        private static int GetVicBankBase(byte dd00, byte dd02)
        {

            byte effectivePortA = (byte)((dd00 & dd02) | (~dd02 & 0xFF));
            int sel = effectivePortA & 0x03;
            return (3 - sel) * 0x4000;
        }

        /// <summary>Selects character ROM or VIC-visible RAM for the current character-generator address.</summary>
        /// <param name="charAddr">The VIC character generator base address.</param>
        /// <param name="bank">The active VIC memory bank base.</param>
        /// <param name="src">The source byte buffer to read from.</param>
        /// <param name="baseIdx">Receives the base index within the selected character source.</param>
        private void ResolveCharSource(int charAddr, int bank, out byte[] src, out int baseIdx)
        {
            int withinBank = charAddr - bank;
            bool isShadowBank = (bank == 0x0000 || bank == 0x8000);
            if (isShadowBank && withinBank == 0x1000)
            {
                src = charRom;
                baseIdx = 0x0000;
            }
            else if (isShadowBank && withinBank == 0x1800)
            {
                src = charRom;
                baseIdx = 0x0800;
            }
            else
            {
                src = cpu.memory.Memory;
                baseIdx = charAddr;
            }
        }

        /// <summary>Fills one complete output line with a C64 palette color.</summary>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="colorIdx">The C64 palette color index.</param>
        private void FillLineSolid(int y, byte colorIdx)
        {
            int c = C64Palette[colorIdx & 0x0F];
            int p = (y * FrameW + FramePlayfieldX) * 4;
            int end = p + ScreenW * 4;
            while (p < end)
            {
                renderBuf[p] = (byte)c;
                renderBuf[p + 1] = (byte)(c >> 8);
                renderBuf[p + 2] = (byte)(c >> 16);
                renderBuf[p + 3] = 0xFF;
                p += 4;
            }
        }

        /// <summary>Paints a frame-line span while replaying captured border-color writes at their raster positions.</summary>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="rasterLine">The VIC raster line to inspect.</param>
        /// <param name="xStart">The first X coordinate in the range.</param>
        /// <param name="xEnd">The X coordinate just after the range.</param>
        /// <param name="fallbackBorderIdx">The border color index to use when no raster event overrides it.</param>
        private void FillFrameLineWithBorderEvents(int y, int rasterLine, int xStart, int xEnd, byte fallbackBorderIdx)
        {
            if (xStart < 0) xStart = 0;
            if (xEnd >= FrameW) xEnd = FrameW - 1;
            if (xStart > xEnd) return;

            if (rasterLine < 0 || rasterLine >= rasterWriteEvents.Length)
            {
                FillFrameLineRange(y, xStart, xEnd, C64Palette[fallbackBorderIdx & 0x0F]);
                return;
            }

            lock (rasterWriteEventLock)
            {
                List<RasterWriteEvent> events = rasterWriteEvents[rasterLine];
                bool foundD020 = false;
                byte borderIdx = fallbackBorderIdx;
                int cursor = xStart;

                for (int i = 0; i < events.Count; i++)
                {
                    RasterWriteEvent evt = events[i];
                    if (evt.Address != 0xD020)
                        continue;

                    int eventX = RasterCycleToFrameX(evt.Cycle);
                    if (!foundD020)
                    {
                        borderIdx = (byte)(evt.OldValue & 0x0F);
                        foundD020 = true;
                    }

                    if (eventX > xStart)
                    {
                        int segmentEnd = Math.Min(eventX - 1, xEnd);
                        if (cursor <= segmentEnd)
                            FillFrameLineRange(y, cursor, segmentEnd, C64Palette[borderIdx & 0x0F]);
                        cursor = Math.Max(cursor, eventX);
                    }

                    borderIdx = (byte)(evt.NewValue & 0x0F);
                    if (cursor > xEnd)
                        return;
                }

                FillFrameLineRange(y, cursor, xEnd, C64Palette[borderIdx & 0x0F]);
            }
        }

        /// <summary>Fills a clipped horizontal span in the rendered C64 frame.</summary>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="xStart">The first X coordinate in the range.</param>
        /// <param name="xEnd">The X coordinate just after the range.</param>
        /// <param name="argb">The packed ARGB color value.</param>
        private void FillFrameLineRange(int y, int xStart, int xEnd, int argb)
        {
            if (xStart < 0) xStart = 0;
            if (xEnd >= FrameW) xEnd = FrameW - 1;
            if (xStart > xEnd) return;

            int p = (y * FrameW + xStart) * 4;
            int count = xEnd - xStart + 1;
            for (int i = 0; i < count; i++)
            {
                renderBuf[p] = (byte)argb;
                renderBuf[p + 1] = (byte)(argb >> 8);
                renderBuf[p + 2] = (byte)(argb >> 16);
                renderBuf[p + 3] = 0xFF;
                p += 4;
            }
        }

        /// <summary>Maps a raster cycle to a frame X coordinate.</summary>
        /// <param name="cycle">The raster cycle to convert.</param>
        private static int RasterCycleToFrameX(int cycle)
        {
            // PAL cycle 17 starts the first eight-dot graphics cell.
            return FramePlayfieldX + (cycle - 16) * 8;
        }

        /// <summary>Paints a foreground-line span while replaying captured border-color changes.</summary>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="xStart">The first X coordinate in the range.</param>
        /// <param name="xEnd">The X coordinate just after the range.</param>
        /// <param name="fallbackBorderIdx">The border color index to use when no raster event overrides it.</param>
        private void FillLineRangeWithBorderEvents(int y, int xStart, int xEnd, byte fallbackBorderIdx)
        {
            if (xStart < 0) xStart = 0;
            if (xEnd >= ScreenW) xEnd = ScreenW - 1;
            if (xStart > xEnd) return;

            int rasterLine = y + FrameFirstRasterLine;
            FillFrameLineWithBorderEvents(
                y,
                rasterLine,
                FramePlayfieldX + xStart,
                FramePlayfieldX + xEnd,
                fallbackBorderIdx);
        }

        /// <summary>Covers the active display edges according to the VIC horizontal and vertical border latches.</summary>
        /// <param name="frameY">The frame-buffer scanline to render.</param>
        /// <param name="playY">The current VIC playfield line.</param>
        /// <param name="d011">The VIC D011 control register value.</param>
        /// <param name="d016">The VIC D016 control register value.</param>
        private void ApplyInnerBorders(int frameY, int playY, byte d011, byte d016, bool horizontalBorderOpen, bool verticalBorderOpen)
        {
            byte borderIdx = (byte)(cpu.memory.Memory[0xD020] & 0x0F);

            bool row25 = (d011 & 0x08) != 0;
            int firstVisibleY = row25 ? 0 : 4;
            int lastVisibleYExclusive = row25 ? ScreenH : (ScreenH - 4);

            if (verticalBorderOpen && playY >= 0 && playY < firstVisibleY)
            {
                FillLineRangeWithBorderEvents(frameY, 0, ScreenW - 1, borderIdx);
                Array.Clear(fgLine, 0, fgLine.Length);
                return;
            }

            if (!verticalBorderOpen && (playY < firstVisibleY || playY >= lastVisibleYExclusive))
            {
                FillLineRangeWithBorderEvents(frameY, 0, ScreenW - 1, borderIdx);
                Array.Clear(fgLine, 0, fgLine.Length);
                return;
            }

            bool col40 = (d016 & 0x08) != 0;
            if (!horizontalBorderOpen && !col40)
            {
                FillLineRangeWithBorderEvents(frameY, 0, 6, borderIdx);
                FillLineRangeWithBorderEvents(frameY, ScreenW - 7, ScreenW - 1, borderIdx);
                ClearFgLineRange(0, 6);
                ClearFgLineRange(ScreenW - 7, ScreenW - 1);
            }
        }

        /// <summary>Paints the overscan region outside the VIC active display.</summary>
        /// <param name="frameY">The frame-buffer scanline to render.</param>
        private void ApplyOuterBorders(int frameY, bool horizontalBorderOpen)
        {
            byte borderIdx = (byte)(cpu.memory.Memory[0xD020] & 0x0F);
            int rasterLine = frameY + FrameFirstRasterLine;

            if (!horizontalBorderOpen)
            {
                FillFrameLineWithBorderEvents(frameY, rasterLine, 0, FramePlayfieldX - 1, borderIdx);
                FillFrameLineWithBorderEvents(frameY, rasterLine, FramePlayfieldX + ScreenW, FrameW - 1, borderIdx);
            }
        }

        /// <summary>Determines whether a raster line changed selected bits of a VIC register.</summary>
        /// <param name="line">The raster line to inspect.</param>
        /// <param name="address">The VIC register address to inspect.</param>
        /// <param name="mask">The bits that affect the border latch approximation.</param>
        private bool HasRasterBitChange(int line, ushort address, byte mask)
        {
            if (line < 0 || line >= rasterWriteEvents.Length)
                return false;

            lock (rasterWriteEventLock)
            {
                List<RasterWriteEvent> events = rasterWriteEvents[line];
                for (int i = 0; i < events.Count; i++)
                {
                    RasterWriteEvent evt = events[i];
                    if (evt.Address == address && ((evt.OldValue ^ evt.NewValue) & mask) != 0)
                        return true;
                }
            }

            return false;
        }

        /// <summary>Determines whether selected register bits changed recently enough to approximate a border latch.</summary>
        /// <param name="line">The current raster line.</param>
        /// <param name="address">The VIC register address to inspect.</param>
        /// <param name="mask">The bits that affect the latch approximation.</param>
        /// <param name="maxLinesBack">The number of previous raster lines to inspect, wrapping across the frame.</param>
        private bool HasRecentRasterBitChange(int line, ushort address, byte mask, int maxLinesBack)
        {
            if (line < 0 || line >= rasterWriteEvents.Length)
                return false;

            int limit = Math.Min(maxLinesBack, rasterWriteEvents.Length - 1);
            for (int delta = 0; delta <= limit; delta++)
            {
                int checkLine = line - delta;
                if (checkLine < 0)
                    checkLine += rasterWriteEvents.Length;

                if (HasRasterBitChange(checkLine, address, mask))
                    return true;
            }

            return false;
        }

        /// <summary>Approximates whether the vertical border latch is open for a raster line.</summary>
        /// <param name="line">The raster line to inspect.</param>
        /// <param name="playY">The raster line relative to the normal playfield top.</param>
        /// <param name="d011">The VIC D011 control register value.</param>
        private bool IsVerticalBorderOpenForLine(int line, int playY, byte d011)
        {
            if (HasRecentRasterBitChange(line, 0xD011, 0x08, PalRasterLines - 1))
                return true;

            bool row25 = (d011 & 0x08) != 0;
            int lastVisibleYExclusive = row25 ? ScreenH : (ScreenH - 4);
            if (playY < lastVisibleYExclusive)
                return false;

            int bottomTriggerStart = VisibleTop + ScreenH - 8;
            int bottomTriggerEnd = VisibleTop + ScreenH + 8;
            return HasRasterWriteInRange(0xD011, bottomTriggerStart, bottomTriggerEnd);
        }

        /// <summary>Determines whether a VIC register was written in a raster-line range.</summary>
        /// <param name="address">The VIC register address to inspect.</param>
        /// <param name="firstLine">The first raster line in the range.</param>
        /// <param name="lastLine">The last raster line in the range.</param>
        private bool HasRasterWriteInRange(ushort address, int firstLine, int lastLine)
        {
            firstLine = Math.Max(0, firstLine);
            lastLine = Math.Min(rasterWriteEvents.Length - 1, lastLine);
            if (firstLine > lastLine)
                return false;

            lock (rasterWriteEventLock)
            {
                for (int line = firstLine; line <= lastLine; line++)
                {
                    List<RasterWriteEvent> events = rasterWriteEvents[line];
                    for (int i = 0; i < events.Count; i++)
                    {
                        if (events[i].Address == address)
                            return true;
                    }
                }
            }

            return false;
        }

        /// <summary>Clears a clipped span in the foreground-occupancy mask used for sprite priority.</summary>
        /// <param name="xStart">The first X coordinate in the range.</param>
        /// <param name="xEnd">The X coordinate just after the range.</param>
        private void ClearFgLineRange(int xStart, int xEnd)
        {
            if (xStart < 0) xStart = 0;
            if (xEnd >= ScreenW) xEnd = ScreenW - 1;
            if (xStart > xEnd) return;
            Array.Clear(fgLine, xStart, xEnd - xStart + 1);
        }

        /// <summary>Renders one VIC standard-text raster row from screen, color, and character memory.</summary>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="charAddr">The VIC character generator base address.</param>
        /// <param name="bg">The background color index.</param>
        /// <param name="bank">The active VIC memory bank base.</param>
        /// <param name="colorRow">The cached color RAM row for this scanline.</param>
        /// <param name="cachedScreenRow">The cached screen RAM row for this scanline.</param>
        /// <param name="dy">The row offset within the current character cell.</param>
        private void RenderLineStandardText(int y, int charAddr, byte bg, int bank, byte[] colorRow, byte[] cachedScreenRow, int dy)
        {
            ResolveCharSource(charAddr, bank, out byte[] cs, out int cb);
            int bgC = C64Palette[bg];
            bool charFromVicRam = ReferenceEquals(cs, cpu.memory.Memory) && cb >= 0xD000 && cb < 0xE000;

            int lineStart = (y * FrameW + FramePlayfieldX) * 4;
            int fgBase = 0;

            for (int col = 0; col < 40; col++)
            {
                byte code = cachedScreenRow[col];
                int fgC = C64Palette[colorRow[col] & 0x0F];
                int charByteAddr = cb + code * 8 + dy;
                byte bits = charFromVicRam
                    ? cpu.memory.ReadVicByte((ulong)charByteAddr)
                    : cs[charByteAddr];
                int p = lineStart + col * 32;

                for (int dx = 0; dx < 8; dx++)
                {
                    bool on = (bits & (0x80 >> dx)) != 0;
                    int c = on ? fgC : bgC;
                    renderBuf[p] = (byte)c;
                    renderBuf[p + 1] = (byte)(c >> 8);
                    renderBuf[p + 2] = (byte)(c >> 16);
                    renderBuf[p + 3] = 0xFF;
                    fgLine[fgBase + dx] = on;
                    p += 4;
                }
                fgBase += 8;
            }
        }

        /// <summary>Renders one VIC multicolor-text raster row with shared and per-character colors.</summary>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="charAddr">The VIC character generator base address.</param>
        /// <param name="bg0">The background color 0 index.</param>
        /// <param name="bg1">The background color 1 index.</param>
        /// <param name="bg2">The background color 2 index.</param>
        /// <param name="bank">The active VIC memory bank base.</param>
        /// <param name="colorRow">The cached color RAM row for this scanline.</param>
        /// <param name="cachedScreenRow">The cached screen RAM row for this scanline.</param>
        /// <param name="dy">The row offset within the current character cell.</param>
        private void RenderLineMulticolorText(int y, int charAddr, byte bg0, byte bg1, byte bg2, int bank, byte[] colorRow, byte[] cachedScreenRow, int dy)
        {
            ResolveCharSource(charAddr, bank, out byte[] cs, out int cb);
            int bgC = C64Palette[bg0];
            int[] mcc = [bgC, C64Palette[bg1], C64Palette[bg2], 0];
            bool charFromVicRam = ReferenceEquals(cs, cpu.memory.Memory) && cb >= 0xD000 && cb < 0xE000;

            int lineStart = (y * FrameW + FramePlayfieldX) * 4;
            int fgBase = 0;

            for (int col = 0; col < 40; col++)
            {
                byte code = cachedScreenRow[col];
                byte colRam = (byte)(colorRow[col] & 0x0F);
                bool cellMc = (colRam & 0x08) != 0;
                int fgC = C64Palette[colRam & (cellMc ? 0x07 : 0x0F)];
                int charByteAddr = cb + code * 8 + dy;
                byte bits = charFromVicRam
                    ? cpu.memory.ReadVicByte((ulong)charByteAddr)
                    : cs[charByteAddr];
                int p = lineStart + col * 32;

                if (cellMc)
                {
                    mcc[3] = fgC;
                    for (int pair = 0; pair < 4; pair++)
                    {
                        int pix = (bits >> ((3 - pair) * 2)) & 0x03;
                        int c = mcc[pix];
                        bool fg = pix >= 2;
                        renderBuf[p] = (byte)c;
                        renderBuf[p + 1] = (byte)(c >> 8);
                        renderBuf[p + 2] = (byte)(c >> 16);
                        renderBuf[p + 3] = 0xFF;
                        renderBuf[p + 4] = (byte)c;
                        renderBuf[p + 5] = (byte)(c >> 8);
                        renderBuf[p + 6] = (byte)(c >> 16);
                        renderBuf[p + 7] = 0xFF;
                        fgLine[fgBase + pair * 2] = fg;
                        fgLine[fgBase + pair * 2 + 1] = fg;
                        p += 8;
                    }
                }
                else
                {
                    for (int dx = 0; dx < 8; dx++)
                    {
                        bool on = (bits & (0x80 >> dx)) != 0;
                        int c = on ? fgC : bgC;
                        renderBuf[p] = (byte)c;
                        renderBuf[p + 1] = (byte)(c >> 8);
                        renderBuf[p + 2] = (byte)(c >> 16);
                        renderBuf[p + 3] = 0xFF;
                        fgLine[fgBase + dx] = on;
                        p += 4;
                    }
                }
                fgBase += 8;
            }
        }

        /// <summary>Renders one VIC extended-background text row using the character-code background selection bits.</summary>
        /// <param name="y">The Y coordinate in pixels.</param>
        /// <param name="charAddr">The VIC character generator base address.</param>
        /// <param name="bg0">The background color 0 index.</param>
        /// <param name="bg1">The background color 1 index.</param>
        /// <param name="bg2">The background color 2 index.</param>
        /// <param name="bg3">The background color 3 index.</param>
        /// <param name="bank">The active VIC memory bank base.</param>
        /// <param name="colorRow">The cached color RAM row for this scanline.</param>
        /// <param name="cachedScreenRow">The cached screen RAM row for this scanline.</param>
        /// <param name="dy">The row offset within the current character cell.</param>
        private void RenderLineExtendedBgText(int y, int charAddr, byte bg0, byte bg1, byte bg2, byte bg3, int bank, byte[] colorRow, byte[] cachedScreenRow, int dy)
        {
            ResolveCharSource(charAddr, bank, out byte[] cs, out int cb);
            int[] bgC = [C64Palette[bg0], C64Palette[bg1], C64Palette[bg2], C64Palette[bg3]];
            bool charFromVicRam = ReferenceEquals(cs, cpu.memory.Memory) && cb >= 0xD000 && cb < 0xE000;

            int lineStart = (y * FrameW + FramePlayfieldX) * 4;
            int fgBase = 0;

            for (int col = 0; col < 40; col++)
            {
                byte code = cachedScreenRow[col];

                int fgC = C64Palette[colorRow[col] & 0x0F];
                int bgIdx = (code >> 6) & 0x03;
                int bgColor = bgC[bgIdx];
                int charByteAddr = cb + (code & 0x3F) * 8 + dy;
                byte bits = charFromVicRam
                    ? cpu.memory.ReadVicByte((ulong)charByteAddr)
                    : cs[charByteAddr];
                int p = lineStart + col * 32;

                for (int dx = 0; dx < 8; dx++)
                {
                    bool on = (bits & (0x80 >> dx)) != 0;
                    int c = on ? fgC : bgColor;
                    renderBuf[p] = (byte)c;
                    renderBuf[p + 1] = (byte)(c >> 8);
                    renderBuf[p + 2] = (byte)(c >> 16);
                    renderBuf[p + 3] = 0xFF;
                    fgLine[fgBase + dx] = on;
                    p += 4;
                }
                fgBase += 8;
            }
        }

        private void RenderLineBitmap(int y, int bitmapAddr, byte bg0, byte d016)
        {
            // The VIC can switch resolution and fine scroll between bitmap
            // fetches. A later write must leave the pixels to its left intact.
            Span<byte> controls = stackalloc byte[40];
            controls.Fill(d016);
            lock (rasterWriteEventLock)
            {
                foreach (var evt in rasterWriteEvents[y + FrameFirstRasterLine])
                {
                    if (evt.Address != 0xD016)
                        continue;
                    int col = (RasterCycleToFrameX(evt.Cycle) - FramePlayfieldX) / 8;
                    if (col > 0 && col < 40)
                        controls[col..].Fill(evt.NewValue);
                }
            }

            int start = (y * FrameW + FramePlayfieldX) * 4;
            int end = 0;
            for (int col = 0; col < 40; col++)
            {
                int x = col * 8 + (controls[col] & 7);
                if (x > end)
                    FillFrameLineRange(y, FramePlayfieldX + end, FramePlayfieldX + x - 1, C64Palette[bg0]);
                end = x + 8;

                int vc = (videoCounterBase + col) & 0x3FF;
                byte bits = cpu.memory.ReadVicByte((ulong)(bitmapAddr + vc * 8 + rowCounter));
                byte colors = cachedScreenRow[col];
                bool multicolor = (controls[col] & 0x10) != 0;
                for (int dx = 0; dx < 8 && x < ScreenW; dx++, x++)
                {
                    int pixel = multicolor ? (bits >> (6 - (dx & 6))) & 3 : (bits >> (7 - dx)) & 1;
                    int index = multicolor
                        ? pixel switch { 0 => bg0, 1 => colors >> 4, 2 => colors & 15, _ => cachedColorRow[col] & 15 }
                        : pixel == 0 ? colors & 15 : colors >> 4;
                    int color = C64Palette[index];
                    int p = start + x * 4;
                    renderBuf[p] = (byte)color;
                    renderBuf[p + 1] = (byte)(color >> 8);
                    renderBuf[p + 2] = (byte)(color >> 16);
                    renderBuf[p + 3] = 0xFF;
                    fgLine[x] = multicolor ? pixel >= 2 : pixel != 0;
                }
            }
        }

        /// <summary>Advances the per-sprite vertical display latches for a raster line.</summary>
        /// <param name="line">The raster line being processed.</param>
        /// <param name="mem">The emulated memory buffer to inspect.</param>
        private void UpdateSpriteDisplayStateForLine(int line, byte[] mem)
        {
            if (line == spriteDisplayStateLine)
                return;

            bool sequential = spriteDisplayStateLine >= 0
                && line == ((spriteDisplayStateLine + 1) % PalRasterLines);

            if (!sequential)
            {
                Array.Clear(spriteDisplayActive, 0, spriteDisplayActive.Length);
                Array.Clear(spriteDisplayFrameX, 0, spriteDisplayFrameX.Length);
                Array.Clear(spriteDisplayMcBase, 0, spriteDisplayMcBase.Length);
                Array.Clear(spriteDisplayColor, 0, spriteDisplayColor.Length);
                Array.Clear(spriteDisplayXExpand, 0, spriteDisplayXExpand.Length);
                Array.Clear(spriteDisplayMulticolor, 0, spriteDisplayMulticolor.Length);
                Array.Clear(spriteDisplayPriority, 0, spriteDisplayPriority.Length);
                spriteRepeatMask = 0;
                spriteCrunchMask = 0;
            }
            else
            {
                byte spriteYExpand = mem[0xD017];
                for (int s = 0; s < 8; s++)
                {
                    if (!spriteDisplayActive[s])
                        continue;

                    int mask = 1 << s;
                    if ((spriteRepeatMask & mask) != 0)
                        continue;

                    int mcBase = spriteDisplayMcBase[s];
                    int mc = (mcBase + 3) & 0x3F;
                    // On a crunch the VIC combines alternating bits of MC and
                    // MCBASE. DMA still ends only when the six-bit counter hits 63.
                    if ((spriteCrunchMask & mask) != 0)
                        mc = ((mc | mcBase) & 0x15) | ((mc & mcBase) & 0x2A);

                    spriteDisplayMcBase[s] = mc;
                    if (mc == 63)
                        spriteDisplayActive[s] = false;
                }

                // Late in the line Y expansion toggles the advance flip-flop
                // for the next row, after the current row has been counted.
                spriteRepeatMask = (byte)(spriteYExpand & ~spriteRepeatMask);
                spriteCrunchMask = 0;
            }

            StartSpritesForLine(line, mem);

            // Sprite pointer fetches straddle the line boundary, before a
            // $D018 split can select a new screen for character fetches.
            spriteScreenOffset = (mem[0xD018] & 0xF0) << 6;
            spriteDisplayStateLine = line;
        }

        /// <summary>Starts sprites whose Y compare matches the current raster line.</summary>
        /// <param name="line">The raster line being processed.</param>
        /// <param name="mem">The emulated memory buffer to inspect.</param>
        private void StartSpritesForLine(int line, byte[] mem)
        {
            byte spriteEnable = mem[0xD015];
            byte spriteXHigh = mem[0xD010];
            byte spriteXExpand = mem[0xD01D];
            byte spriteMulticolor = mem[0xD01C];
            byte spritePriority = mem[0xD01B];
            int lowRaster = line & 0xFF;

            for (int s = 0; s < 8; s++)
            {
                int mask = 1 << s;
                if ((spriteEnable & mask) == 0)
                    continue;
                if (spriteDisplayActive[s])
                    continue;

                int spriteY = mem[0xD001 + s * 2];
                if (lowRaster != ((spriteY + 1) & 0xFF))
                    continue;

                spriteDisplayActive[s] = true;
                int sx = mem[0xD000 + s * 2] | (((spriteXHigh & mask) != 0) ? 0x100 : 0);
                spriteDisplayFrameX[s] = sx + FramePlayfieldX - 24;
                spriteDisplayMcBase[s] = 0;
                spriteDisplayColor[s] = (byte)(mem[0xD027 + s] & 0x0F);
                spriteDisplayXExpand[s] = (spriteXExpand & mask) != 0;
                spriteDisplayMulticolor[s] = (spriteMulticolor & mask) != 0;
                spriteDisplayPriority[s] = (spritePriority & mask) != 0;
                spriteRepeatMask = (byte)((spriteRepeatMask & ~mask) | (mem[0xD017] & mask));
            }
        }

        /// <summary>
        /// Renders all enabled sprites that intersect the current scanline, including expansion, multicolor, priority, and collision state.
        /// </summary>
        /// <param name="frameY">The frame-buffer scanline to render.</param>
        /// <param name="bank">The active VIC memory bank base.</param>
        /// <param name="spritePtrs">The per-sprite data pointers.</param>
        private void RenderSpritesScanline(int frameY, byte d011, byte d016, bool horizontalBorderOpen, bool verticalBorderOpen, int bank, byte[] spritePtrs)
        {
            for (int s = 7; s >= 0; s--)
            {
                if (!spriteDisplayActive[s]) continue;

                int frameSpriteX = spriteDisplayFrameX[s];

                bool xExp = spriteDisplayXExpand[s];
                bool mc = spriteDisplayMulticolor[s];
                bool behindBg = spriteDisplayPriority[s];
                int color = C64Palette[spriteDisplayColor[s] & 0x0F];
                int mcBase = spriteDisplayMcBase[s] & 0x3F;
                if (mcBase == 63) continue;

                // The pointer is fetched every line, even during Y expansion.
                int dataAddr = bank + spritePtrs[s] * 64;
                int rowByte0 = mcBase;
                int rowByte1 = (mcBase + 1) & 0x3F;
                int rowByte2 = (mcBase + 2) & 0x3F;
                int rowBits =
                    (cpu.memory.ReadVicByte((ulong)(dataAddr + rowByte0)) << 16) |
                    (cpu.memory.ReadVicByte((ulong)(dataAddr + rowByte1)) << 8) |
                    cpu.memory.ReadVicByte((ulong)(dataAddr + rowByte2));

                if (mc)
                {
                    // The shared colours can change between rows of a sprite.
                    int mc1 = C64Palette[cpu.memory.Memory[0xD025] & 0x0F];
                    int mc2 = C64Palette[cpu.memory.Memory[0xD026] & 0x0F];
                    for (int p = 0; p < 12; p++)
                    {
                        int code = (rowBits >> ((11 - p) * 2)) & 0x03;
                        if (code == 0) continue;
                        int c = code switch { 1 => mc1, 2 => color, _ => mc2 };
                        int basePix = p * 2 * (xExp ? 2 : 1);
                        int width = 2 * (xExp ? 2 : 1);
                        for (int w = 0; w < width; w++)
                            PaintSpritePixelLine(frameSpriteX + basePix + w, frameY, c, behindBg, s, d011, d016, horizontalBorderOpen, verticalBorderOpen);
                    }
                }
                else
                {
                    for (int p = 0; p < 24; p++)
                    {
                        if ((rowBits & (1 << (23 - p))) == 0) continue;
                        int basePix = p * (xExp ? 2 : 1);
                        int width = xExp ? 2 : 1;
                        for (int w = 0; w < width; w++)
                            PaintSpritePixelLine(frameSpriteX + basePix + w, frameY, color, behindBg, s, d011, d016, horizontalBorderOpen, verticalBorderOpen);
                    }
                }
            }
        }

        /// <summary>Composites a sprite pixel run with VIC border, foreground-priority, and collision rules.</summary>
        /// <param name="frameX">The frame-buffer X coordinate.</param>
        /// <param name="frameY">The frame-buffer scanline to render.</param>
        /// <param name="color">The palette color index to draw.</param>
        /// <param name="behindBg">Whether the sprite pixel should appear behind foreground graphics.</param>
        /// <param name="spriteIdx">The sprite index being rendered.</param>
        private void PaintSpritePixelLine(int frameX, int frameY, int color, bool behindBg, int spriteIdx, byte d011, byte d016, bool horizontalBorderOpen, bool verticalBorderOpen)
        {
            if (frameX < 0 || frameX >= FrameW || frameY < 0 || frameY >= FrameH) return;
            byte myBit = (byte)(1 << spriteIdx);
            byte[] mem = cpu.memory.Memory;

            int playfieldX = frameX - FramePlayfieldX;
            bool inPlayfield = playfieldX >= 0 && playfieldX < ScreenW;

            byte priorSprites = spriteLine[frameX];
            byte priorOtherSprites = (byte)(priorSprites & ~myBit);
            if (priorOtherSprites != 0)
            {
                mem[0xD01E] |= (byte)(priorOtherSprites | myBit);
                if ((mem[0xD01A] & 0x04) != 0 && (mem[0xD019] & 0x04) == 0)
                {
                    mem[0xD019] |= 0x84;
                    cpu.SetIrqLine(true);
                }
            }

            bool foreground = inPlayfield && fgLine[playfieldX];
            if (foreground)
            {
                mem[0xD01F] |= myBit;
                if ((mem[0xD01A] & 0x02) != 0 && (mem[0xD019] & 0x02) == 0)
                {
                    mem[0xD019] |= 0x82;
                    cpu.SetIrqLine(true);
                }
            }

            spriteLine[frameX] |= myBit;

            if (behindBg && foreground) return;
            if (IsSpritePixelHiddenByBorder(frameX, frameY, d011, d016, horizontalBorderOpen, verticalBorderOpen)) return;

            int p = (frameY * FrameW + frameX) * 4;
            renderBuf[p] = (byte)color;
            renderBuf[p + 1] = (byte)(color >> 8);
            renderBuf[p + 2] = (byte)(color >> 16);
            renderBuf[p + 3] = 0xFF;
        }

        /// <summary>Determines whether a closed border should cover a sprite pixel.</summary>
        /// <param name="frameX">The frame-buffer X coordinate.</param>
        /// <param name="frameY">The frame-buffer Y coordinate.</param>
        /// <param name="d011">The VIC D011 control register value.</param>
        /// <param name="d016">The VIC D016 control register value.</param>
        /// <param name="horizontalBorderOpen">Whether this raster line opened the horizontal border.</param>
        /// <param name="verticalBorderOpen">Whether this raster line opened the vertical border.</param>
        private static bool IsSpritePixelHiddenByBorder(int frameX, int frameY, byte d011, byte d016, bool horizontalBorderOpen, bool verticalBorderOpen)
        {
            int playY = frameY + FrameFirstRasterLine - VisibleTop;
            bool row25 = (d011 & 0x08) != 0;
            int firstVisibleY = row25 ? 0 : 4;
            int lastVisibleYExclusive = row25 ? ScreenH : (ScreenH - 4);
            if (!verticalBorderOpen && (playY < firstVisibleY || playY >= lastVisibleYExclusive))
                return true;

            int playfieldX = frameX - FramePlayfieldX;
            if (playfieldX < 0 || playfieldX >= ScreenW)
                return !horizontalBorderOpen;

            bool col40 = (d016 & 0x08) != 0;
            if (!horizontalBorderOpen && !col40 && (playfieldX < 7 || playfieldX >= ScreenW - 7))
                return true;

            return false;
        }

        /// <summary>Prompts for a path and saves the current raw C64 framebuffer as PNG.</summary>
        public void TakeScreenshot()
        {
            try
            {
                RedrawScreen();

                GL glApi = gl ?? throw new InvalidOperationException("OpenGL API is not initialized.");
                SDL_GL_MakeCurrent(window, glContext);
                SDL_GetWindowSize(window, out int width, out int height);

                byte[] rgbaBottomUp = new byte[width * height * 4];
                unsafe
                {
                    fixed (byte* p = rgbaBottomUp)
                    {
                        glApi.ReadPixels(0, 0, (uint)width, (uint)height, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                    }
                }

                byte[] bgraTopDown = new byte[rgbaBottomUp.Length];
                int stride = width * 4;
                for (int y = 0; y < height; y++)
                {
                    int src = (height - 1 - y) * stride;
                    int dst = y * stride;
                    for (int x = 0; x < width; x++)
                    {
                        bgraTopDown[dst++] = rgbaBottomUp[src + 2];
                        bgraTopDown[dst++] = rgbaBottomUp[src + 1];
                        bgraTopDown[dst++] = rgbaBottomUp[src];
                        bgraTopDown[dst++] = rgbaBottomUp[src + 3];
                        src += 4;
                    }
                }

                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                string filename = $"c64_screenshot_{timestamp}.png";
                WritePng(filename, bgraTopDown, width, height);
                Console.Error.WriteLine($"[SCREENSHOT] Saved to {filename}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Screenshot failed: {ex.Message}");
            }
        }

        /// <summary>Takes an undistorted screenshot of the raw C64 frame buffer.</summary>
        public void TakeViewportScreenshot()
        {
            try
            {
                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                byte[] snapshot = new byte[FrameW * FrameH * 4];
                lock (swapLock)
                {
                    System.Buffer.BlockCopy(displayBuf, 0, snapshot, 0, displayBuf.Length);
                }

                string viewportFilename = $"c64_viewport_screenshot_{timestamp}.png";
                WritePng(viewportFilename, snapshot, FrameW, FrameH);
                Console.Error.WriteLine($"[VIEWPORT SCREENSHOT] Saved to {viewportFilename}");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Viewport screenshot failed: {ex.Message}");
            }
        }

        /// <summary>Encodes a BGRA framebuffer as a minimal non-interlaced RGBA PNG file.</summary>
        /// <param name="path">The path of the file to use.</param>
        /// <param name="argbData">The ARGB pixel data to encode.</param>
        /// <param name="width">The width in pixels.</param>
        /// <param name="height">The height in pixels.</param>
        private static void WritePng(string path, byte[] argbData, int width, int height)
        {
            using (var fs = File.Create(path))
            {

                fs.Write([137, 80, 78, 71, 13, 10, 26, 10]);

                byte[] ihdr = new byte[13];
                WriteUInt32BigEndian(ihdr, 0, (uint)width);
                WriteUInt32BigEndian(ihdr, 4, (uint)height);
                ihdr[8] = 8;
                ihdr[9] = 6;
                ihdr[10] = 0;
                ihdr[11] = 0;
                ihdr[12] = 0;
                WritePngChunk(fs, "IHDR", ihdr);

                int stride = width * 4;
                byte[] raw = new byte[height * (stride + 1)];
                int dst = 0;
                for (int y = 0; y < height; y++)
                {
                    raw[dst++] = 0;
                    for (int x = 0; x < width; x++)
                    {
                        int idx = (y * width + x) * 4;

                        raw[dst++] = argbData[idx + 2];
                        raw[dst++] = argbData[idx + 1];
                        raw[dst++] = argbData[idx];
                        raw[dst++] = argbData[idx + 3];
                    }
                }

                byte[] compressed;
                using (var compressedMs = new MemoryStream())
                {
                    using (var zlib = new System.IO.Compression.ZLibStream(compressedMs, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
                    {
                        zlib.Write(raw, 0, raw.Length);
                    }

                    compressed = compressedMs.ToArray();
                }

                WritePngChunk(fs, "IDAT", compressed);
                WritePngChunk(fs, "IEND", []);
            }
        }

        /// <summary>Writes a length-prefixed PNG chunk followed by its CRC-32.</summary>
        /// <param name="output">The output stream to write to.</param>
        /// <param name="type">The OpenGL shader or PNG chunk type.</param>
        /// <param name="data">The byte data to process.</param>
        private static void WritePngChunk(Stream output, string type, byte[] data)
        {
            byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
            if (typeBytes.Length != 4)
                throw new ArgumentException("PNG chunk type must be 4 bytes.", nameof(type));

            WriteUInt32BigEndian(output, (uint)data.Length);
            output.Write(typeBytes, 0, typeBytes.Length);
            output.Write(data, 0, data.Length);

            uint crc = Crc32(typeBytes, data);
            WriteUInt32BigEndian(output, crc);
        }

        /// <summary>Stores a 32-bit PNG field in network byte order within a byte buffer.</summary>
        /// <param name="buffer">The byte buffer to read from or write to.</param>
        /// <param name="offset">The starting offset within the buffer.</param>
        /// <param name="value">The value supplied to the operation.</param>
        private static void WriteUInt32BigEndian(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }

        /// <summary>Reads a 32-bit PNG field in network byte order from a byte buffer.</summary>
        /// <param name="buffer">The byte buffer to read from or write to.</param>
        /// <param name="offset">The starting offset within the buffer.</param>
        private static uint ReadUInt32BigEndian(byte[] buffer, int offset)
        {
            return ((uint)buffer[offset] << 24) |
                   ((uint)buffer[offset + 1] << 16) |
                   ((uint)buffer[offset + 2] << 8) |
                   buffer[offset + 3];
        }

        /// <summary>Writes a 32-bit PNG field in network byte order to a stream.</summary>
        /// <param name="output">The output stream to write to.</param>
        /// <param name="value">The value supplied to the operation.</param>
        private static void WriteUInt32BigEndian(Stream output, uint value)
        {
            output.WriteByte((byte)(value >> 24));
            output.WriteByte((byte)(value >> 16));
            output.WriteByte((byte)(value >> 8));
            output.WriteByte((byte)value);
        }

        /// <summary>Computes the PNG CRC-32 across a chunk type and payload.</summary>
        /// <param name="typeBytes">The PNG chunk type bytes.</param>
        /// <param name="data">The byte data to process.</param>
        private static uint Crc32(byte[] typeBytes, byte[] data)
        {
            uint crc = 0xFFFFFFFF;

            for (int i = 0; i < typeBytes.Length; i++)
                crc = Crc32Update(crc, typeBytes[i]);

            for (int i = 0; i < data.Length; i++)
                crc = Crc32Update(crc, data[i]);

            return ~crc;
        }

        /// <summary>Folds one byte into the in-progress PNG CRC-32 value.</summary>
        /// <param name="crc">The running CRC value to update.</param>
        /// <param name="value">The value supplied to the operation.</param>
        private static uint Crc32Update(uint crc, byte value)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++)
            {
                bool lsbSet = (crc & 1) != 0;
                crc >>= 1;
                if (lsbSet)
                    crc ^= 0xEDB88320;
            }

            return crc;
        }
    }
}
