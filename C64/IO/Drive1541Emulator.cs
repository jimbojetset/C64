

using C64.CPU;

namespace C64.IO
{

    internal sealed class Drive1541Emulator
    {
        private const int DriveClockHz = 1_000_000;
        private const int RamSize = 0x0800;
        private const int Via1Base = 0x1800;
        private const int Via2Base = 0x1C00;
        private const int RomBase = 0xC000;
        private const int MaxCyclesPerHostStep = 512;

        private readonly CPU_6510 cpu = new(DriveClockHz);
        private readonly Via6522 via1 = new();
        private readonly Via6522 via2 = new();
        private readonly DiskMechanism disk = new();
        private readonly byte[] ram = new byte[RamSize];
        private readonly byte[] rom;
        private int cycleDebt;
        private bool hostDataRelease = true;
        private bool hostClockRelease = true;
        private bool hostAtnRelease = true;
        private bool lowLevelActivityActive;

        /// <summary>Creates a 1541 CPU, RAM, dual 6522 VIAs, and mechanism around the supplied DOS ROM.</summary>
        /// <param name="rom">The 1541 DOS ROM bytes, normally 16 KiB mapped at $C000-$FFFF.</param>
        private Drive1541Emulator(byte[] rom)
        {
            this.rom = rom;
            cpu.memory.OnMemoryRead = ReadMemory;
            cpu.memory.OnMemoryWrite = WriteMemory;
            Reset();
        }

        /// <summary>Attempts to create a 1541 emulator using a full ROM image or split $C000/$E000 ROM halves.</summary>
        /// <param name="romPaths">Candidate filesystem paths for a full 1541 DOS ROM image.</param>
        public static Drive1541Emulator? TryCreate(params string[] romPaths)
        {
            Drive1541Emulator? splitRom = TryCreateFromSplitRom(romPaths);
            if (splitRom is not null)
                return splitRom;

            foreach (string path in romPaths)
            {
                if (!File.Exists(path))
                    continue;

                byte[] rom = File.ReadAllBytes(path);
                if (rom.Length == 0x4000)
                {
                    if (!HasValidVectors(rom))
                    {
                        Console.Error.WriteLine($"Ignoring 1541 ROM {Path.GetFileName(path)}: reset vector does not point into drive ROM.");
                        continue;
                    }

                    return new Drive1541Emulator(rom);
                }

                if (rom.Length == 0x2000)
                {
                    Console.Error.WriteLine($"Ignoring 1541 ROM {Path.GetFileName(path)}: 8 KiB image needs a matching $E000-$FFFF half.");
                }
            }

            return null;
        }

        /// <summary>Resets the drive CPU, RAM, VIA registers, and IEC output lines.</summary>
        public void Reset()
        {
            Array.Clear(ram);
            cycleDebt = 0;
            hostDataRelease = true;
            hostClockRelease = true;
            hostAtnRelease = true;
            lowLevelActivityActive = false;
            via1.Reset();
            via2.Reset();
            disk.Reset();
            cpu.memory.Memory[0xFFFC] = ReadMemory(0xFFFC, 0);
            cpu.memory.Memory[0xFFFD] = ReadMemory(0xFFFD, 0);
            cpu.ResetNow();
        }

        /// <summary>Attaches a D64 image path to the drive emulation context.</summary>
        /// <param name="path">The path of the attached disk image.</param>
        public void AttachD64(string path)
        {
            AttachD64(D64Image.Load(path));
        }

        public void AttachD64(D64Image image) => disk.Attach(image);

        /// <summary>Ejects the currently attached disk image from the drive emulation context.</summary>
        public void Eject()
        {
            disk.Eject();
        }

        /// <summary>Updates the host-side IEC line release states sampled by the drive VIA.</summary>
        /// <param name="dataRelease">Whether the C64 has released the DATA line.</param>
        /// <param name="clockRelease">Whether the C64 has released the CLOCK line.</param>
        /// <param name="atnRelease">Whether the C64 has released the ATN line.</param>
        public void UpdateHostLines(bool dataRelease, bool clockRelease, bool atnRelease)
        {
            hostDataRelease = dataRelease;
            hostClockRelease = clockRelease;
            hostAtnRelease = atnRelease;
            via1.SetControlInputs(ca1High: !atnRelease, cb1High: !clockRelease, ca2High: true, cb2High: !dataRelease);
        }

        /// <summary>Marks that drive-side uploaded loader activity has started.</summary>
        public void BeginLowLevelActivity()
        {
            lowLevelActivityActive = true;
        }

        public bool TryMemoryCommand(List<byte> command)
        {
            if (command.Count < 5 || command[0] != 'M' || command[1] != '-')
                return false;

            int address = command[3] | (command[4] << 8);
            if (address >= RamSize)
                return false;

            if (command[2] == 'W' && command.Count >= 6)
            {
                int count = command[5];
                if (command.Count < 6 + count || address + count > RamSize)
                    return false;

                command.CopyTo(6, ram, address, count);
                return true;
            }

            if (command[2] != 'E' || command.Count > 0x2A)
                return false;

            // DOS receives the command at $0200-$0229. M-E can jump into
            // code carried in the command itself, after the address bytes.
            command.CopyTo(ram, 0x0200);

            // The KERNAL trap bypassed DOS. Let an RTS resume the interrupted drive code.
            BeginLowLevelActivity();
            ushort returnAddress = (ushort)(cpu.registers.PC - 1);
            ram[0x100 + cpu.registers.S--] = (byte)(returnAddress >> 8);
            ram[0x100 + cpu.registers.S--] = (byte)returnAddress;
            cpu.registers.PC = (ulong)address;
            return true;
        }

        public bool DeviceDataRelease => via1.DataOutputRelease && !via1.AtnAcknowledgeDrivesLow(hostAtnRelease);

        public bool DeviceClockRelease => via1.DeviceClockRelease;

        /// <summary>Steps the drive CPU for approximately the supplied number of host cycles.</summary>
        /// <param name="hostCycles">The number of C64 CPU cycles that have elapsed.</param>
        public void Step(int hostCycles)
        {
            if (hostCycles <= 0)
                return;

            cycleDebt = Math.Min(cycleDebt + hostCycles, MaxCyclesPerHostStep);
            while (cycleDebt > 0)
            {
                cpu.SetIrqLine(via1.IrqAsserted || via2.IrqAsserted);
                int elapsed = cpu.StepInstruction();
                if (elapsed <= 0)
                    break;

                via1.Step(elapsed);
                via2.Step(elapsed);
                disk.Step(elapsed, via2, cpu);
                cpu.SetIrqLine(via1.IrqAsserted || via2.IrqAsserted);
                cycleDebt -= elapsed;
            }
        }

        /// <summary>Reads from the 1541 CPU memory map, including RAM, VIA registers, and DOS ROM.</summary>
        /// <param name="addr">The 1541 CPU address.</param>
        /// <param name="fallback">The fallback memory byte.</param>
        private byte ReadMemory(ulong addr, byte fallback)
        {
            ushort a = (ushort)(addr & 0xFFFF);
            if (a < RamSize)
                return ram[a & (RamSize - 1)];

            if (IsViaAddress(a, Via1Base))
                return via1.Read((byte)(a & 0x0F), hostDataRelease, hostClockRelease, hostAtnRelease);

            if (IsViaAddress(a, Via2Base))
                return via2.Read((byte)(a & 0x0F), disk.ReadPortA(), disk.ReadPortB());

            if (a >= RomBase)
                return rom[a - RomBase];

            return fallback;
        }

        /// <summary>Writes to the 1541 CPU memory map, including RAM and VIA registers.</summary>
        /// <param name="addr">The 1541 CPU address.</param>
        /// <param name="value">The value written by the drive CPU.</param>
        private bool WriteMemory(ulong addr, byte value)
        {
            ushort a = (ushort)(addr & 0xFFFF);
            if (a < RamSize)
            {
                ram[a & (RamSize - 1)] = value;
                TryAccelerateDriveJob(a, value);
                return true;
            }

            if (IsViaAddress(a, Via1Base))
            {
                via1.Write((byte)(a & 0x0F), value);
                return true;
            }

            if (IsViaAddress(a, Via2Base))
            {
                via2.Write((byte)(a & 0x0F), value);
                disk.UpdateControl(via2.PortBOutput);
                return true;
            }

            return a >= RomBase;
        }

        private void TryAccelerateDriveJob(ushort addr, byte value)
        {
            // Only uploaded code gets accelerated reads. DOS writes $80 to these
            // same addresses during its power-on RAM test.
            if (!lowLevelActivityActive || addr > 4 || value != 0x80 || cpu.registers.PC >= RamSize)
                return;

            byte track = ram[0x06 + 2 * addr];
            byte sector = ram[0x07 + 2 * addr];
            if (!disk.TryReadSector(track, sector, out byte[] sectorBytes, out byte id1, out byte id2))
                return;

            // The next job may use the ROM controller. It seeks relative to
            // $22 and compares sector headers against the ID at $12/$13.
            ram[0x12] = id1;
            ram[0x13] = id2;
            ram[0x22] = track;
            Array.Copy(sectorBytes, 0, ram, 0x0300 + 256 * addr, sectorBytes.Length);
            ram[addr] = 0x01;
        }

        /// <summary>Determines whether an address selects a mirrored 6522 VIA register block.</summary>
        /// <param name="addr">The 1541 CPU address.</param>
        /// <param name="baseAddress">The base address of the VIA block.</param>
        private static bool IsViaAddress(ushort addr, int baseAddress)
        {
            return (addr & 0xFC00) == baseAddress;
        }

        /// <summary>Attempts to create a 1541 emulator from split 8 KiB ROM files named 1541-c000.bin and 1541-e000.bin.</summary>
        /// <param name="romPaths">Candidate full-ROM paths whose directories are searched for split ROM halves.</param>
        private static Drive1541Emulator? TryCreateFromSplitRom(string[] romPaths)
        {
            foreach (string path in romPaths)
            {
                string? directory = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(directory))
                    directory = ".";

                string? lowerPath = FindSplitRomHalf(directory, upperHalf: false);
                string? upperPath = FindSplitRomHalf(directory, upperHalf: true);
                if (lowerPath is null || upperPath is null)
                    continue;

                byte[] lower = File.ReadAllBytes(lowerPath);
                byte[] upper = File.ReadAllBytes(upperPath);
                if (lower.Length != 0x2000 || upper.Length != 0x2000)
                {
                    Console.Error.WriteLine("Ignoring split 1541 ROM: both halves must be 8 KiB.");
                    continue;
                }

                byte[] rom = new byte[0x4000];
                Array.Copy(lower, 0, rom, 0x0000, lower.Length);
                Array.Copy(upper, 0, rom, 0x2000, upper.Length);
                if (!HasValidVectors(rom))
                {
                    Console.Error.WriteLine("Ignoring split 1541 ROM: reset vector does not point into drive ROM.");
                    continue;
                }

                return new Drive1541Emulator(rom);
            }

            return null;
        }

        /// <summary>Finds a 1541 split ROM half in a directory, preferring explicit address-labelled filenames.</summary>
        /// <param name="directory">The ROM directory to search.</param>
        /// <param name="upperHalf">Whether to find the $E000-$FFFF half; false finds the $C000-$DFFF half.</param>
        private static string? FindSplitRomHalf(string directory, bool upperHalf)
        {
            if (!Directory.Exists(directory))
                return null;

            string[] paths = Directory.GetFiles(directory, "1541*.bin");
            return paths
                .Where(path => IsSplitRomHalf(path, upperHalf))
                .OrderBy(path => SplitRomPreference(path, upperHalf))
                .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        /// <summary>Determines whether an 8 KiB 1541 ROM file looks like the requested split ROM half.</summary>
        /// <param name="path">The ROM path to inspect.</param>
        /// <param name="upperHalf">Whether to check for the $E000-$FFFF half; false checks for the $C000-$DFFF half.</param>
        private static bool IsSplitRomHalf(string path, bool upperHalf)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length != 0x2000)
                return false;

            bool hasVectors = HasValidUpperHalfVectors(bytes);
            return upperHalf ? hasVectors : !hasVectors;
        }

        /// <summary>Scores split ROM filenames so explicit address-labelled files win over generic names.</summary>
        /// <param name="path">The ROM path to score.</param>
        /// <param name="upperHalf">Whether the file is being considered for the upper ROM half.</param>
        private static int SplitRomPreference(string path, bool upperHalf)
        {
            string name = Path.GetFileName(path).ToUpperInvariant();
            if (upperHalf && name.Contains("E000", StringComparison.Ordinal))
                return 0;
            if (!upperHalf && name.Contains("C000", StringComparison.Ordinal))
                return 0;
            if (!upperHalf && name.Equals("1541.BIN", StringComparison.Ordinal))
                return 1;
            return 2;
        }

        /// <summary>Determines whether a normalized 1541 ROM image has CPU vectors that point into ROM space.</summary>
        /// <param name="rom">The normalized 16 KiB ROM image mapped at $C000-$FFFF.</param>
        private static bool HasValidVectors(byte[] rom)
        {
            ushort resetVector = (ushort)(rom[0x3FFC] | (rom[0x3FFD] << 8));
            return resetVector >= RomBase;
        }

        /// <summary>Determines whether an 8 KiB upper ROM half contains a reset vector into 1541 ROM space.</summary>
        /// <param name="rom">The 8 KiB ROM half mapped at $E000-$FFFF.</param>
        private static bool HasValidUpperHalfVectors(byte[] rom)
        {
            ushort resetVector = (ushort)(rom[0x1FFC] | (rom[0x1FFD] << 8));
            return resetVector >= RomBase;
        }

        private sealed class DiskMechanism
        {
            private const int MinHalfTrack = 2;
            private const int MaxHalfTrack = 70;

            private static readonly byte[] Gcr =
            [
                0x0A, 0x0B, 0x12, 0x13,
                0x0E, 0x0F, 0x16, 0x17,
                0x09, 0x19, 0x1A, 0x1B,
                0x0D, 0x1D, 0x1E, 0x15
            ];

            private D64Image? image;
            private byte[] trackBytes = [];
            private int halfTrack = 36;
            private int currentTrack = -1;
            private int byteIndex;
            private int cycleRemainder;
            private int stepperPhase = -1;
            private bool motorOn;
            private bool byteReadyHigh = true;
            private int readShiftRegister = 0x55;

            /// <summary>Resets the mechanism to a plausible power-on head position and clears cached track data.</summary>
            public void Reset()
            {
                halfTrack = 36;
                currentTrack = -1;
                byteIndex = 0;
                cycleRemainder = 0;
                stepperPhase = -1;
                motorOn = false;
                byteReadyHigh = true;
                readShiftRegister = 0x55;
                trackBytes = [];
            }

            /// <summary>Attaches a D64 image and prepares the current track stream.</summary>
            /// <param name="image">The D64 image to expose through the mechanism.</param>
            public void Attach(D64Image image)
            {
                this.image = image;
                currentTrack = -1;
                EnsureTrackLoaded();
            }

            /// <summary>Removes the D64 image and clears the cached GCR track stream and byte-ready state.</summary>
            public void Eject()
            {
                image = null;
                currentTrack = -1;
                byteIndex = 0;
                cycleRemainder = 0;
                motorOn = false;
                byteReadyHigh = true;
                trackBytes = [];
                readShiftRegister = 0x55;
            }

            /// <summary>Updates motor and stepper state from VIA2 port B control outputs.</summary>
            /// <param name="portB">The VIA2 port B output latch.</param>
            public void UpdateControl(byte portB)
            {
                motorOn = (portB & 0x04) != 0;
                int phase = portB & 0x03;
                if (stepperPhase < 0)
                {
                    stepperPhase = phase;
                    return;
                }

                int delta = (phase - stepperPhase + 4) & 0x03;
                if (delta == 1 && halfTrack < MaxHalfTrack)
                    halfTrack++;
                else if (delta == 3 && halfTrack > MinHalfTrack)
                    halfTrack--;

                stepperPhase = phase;
                EnsureTrackLoaded();
            }

            /// <summary>Advances disk rotation and signals VIA2 when a new GCR byte is available.</summary>
            /// <param name="cycles">The number of elapsed drive CPU cycles.</param>
            /// <param name="via">The disk VIA receiving byte-ready control edges.</param>
            public void Step(int cycles, Via6522 via, CPU_6510 cpu)
            {
                if (!motorOn || trackBytes.Length == 0)
                {
                    via.SetControlInputs(ca1High: true, cb1High: true, ca2High: true, cb2High: true);
                    return;
                }

                // VIA2 PB5/PB6 select 32, 30, 28 or 26 drive cycles per GCR byte.
                int cyclesPerByte = 32 - 2 * ((via.PortBOutput >> 5) & 3);
                cycleRemainder += cycles;
                while (cycleRemainder >= cyclesPerByte)
                {
                    cycleRemainder -= cyclesPerByte;
                    readShiftRegister = ((readShiftRegister << 8) | trackBytes[byteIndex++]) & 0x3FF;
                    if (byteIndex >= trackBytes.Length)
                        byteIndex = 0;

                    byteReadyHigh = !byteReadyHigh;
                    via.SetControlInputs(ca1High: byteReadyHigh, cb1High: IsSyncHigh(), ca2High: true, cb2High: true);
                    // BYTE READY also drives the 6502 SO pin. Loaders poll it with CLV/BVC.
                    if (via.ByteReadyEnabled && IsSyncHigh())
                        cpu.registers.Flags.V = true;
                }
            }

            /// <summary>Reads the current GCR byte exposed through VIA2 port A.</summary>
            public byte ReadPortA()
            {
                return (byte)readShiftRegister;
            }

            /// <summary>Reads disk-side status bits exposed through VIA2 port B inputs.</summary>
            public byte ReadPortB()
            {
                byte value = 0xFF;
                if (!IsSyncHigh())
                    value &= 0x7F;
                return value;
            }

            /// <summary>Reads a raw D64 sector for compatibility paths that emulate a completed DOS job.</summary>
            /// <param name="track">The one-based disk track.</param>
            /// <param name="sector">The zero-based sector number.</param>
            /// <param name="sectorBytes">Receives the 256-byte sector payload.</param>
            public bool TryReadSector(int track, int sector, out byte[] sectorBytes, out byte id1, out byte id2)
            {
                sectorBytes = [];
                id1 = id2 = 0;
                if (image is null || !image.TryReadSector(track, sector, out sectorBytes))
                    return false;

                image.TryGetDiskId(out id1, out id2);
                // A loader can start stepping the head directly after a DOS read.
                halfTrack = track * 2;
                EnsureTrackLoaded();
                return true;
            }

            /// <summary>Determines whether the disk sync input should read high.</summary>
            private bool IsSyncHigh()
            {
                // SYNC is active low after ten consecutive ones. A single
                // $FF can occur within GCR data and must still clock BYTE READY.
                return readShiftRegister != 0x3FF;
            }

            /// <summary>Ensures the cached GCR stream matches the current whole track.</summary>
            private void EnsureTrackLoaded()
            {
                int track = Math.Clamp((halfTrack + 1) / 2, 1, 35);
                if (track == currentTrack)
                    return;

                currentTrack = track;
                byteIndex = 0;
                cycleRemainder = 0;
                readShiftRegister = 0x55;
                trackBytes = image is null ? [] : BuildGcrTrack(image, track);
            }

            /// <summary>Builds an approximate GCR byte stream for a D64 track.</summary>
            /// <param name="image">The source D64 image.</param>
            /// <param name="track">The one-based disk track number.</param>
            private static byte[] BuildGcrTrack(D64Image image, int track)
            {
                int sectors = D64Image.GetSectorCount(track);
                image.TryGetDiskId(out byte id1, out byte id2);
                var output = new List<byte>(sectors * 420);
                for (int sector = 0; sector < sectors; sector++)
                {
                    if (!image.TryReadSector(track, sector, out byte[] sectorBytes))
                        sectorBytes = new byte[256];

                    byte headerChecksum = (byte)(sector ^ track ^ id2 ^ id1);
                    AppendSync(output);
                    AppendGcr(output, [0x08, headerChecksum, (byte)sector, (byte)track, id2, id1, 0x0F, 0x0F]);
                    AppendGap(output, 9);

                    byte dataChecksum = 0;
                    foreach (byte b in sectorBytes)
                        dataChecksum ^= b;

                    var data = new byte[260];
                    data[0] = 0x07;
                    Array.Copy(sectorBytes, 0, data, 1, sectorBytes.Length);
                    data[257] = dataChecksum;
                    data[258] = 0x00;
                    data[259] = 0x00;
                    AppendSync(output);
                    AppendGcr(output, data);
                    AppendGap(output, 16);
                }

                return [.. output];
            }

            /// <summary>Appends a short sync mark to a GCR stream.</summary>
            /// <param name="output">The GCR output buffer.</param>
            private static void AppendSync(List<byte> output)
            {
                for (int i = 0; i < 5; i++)
                    output.Add(0xFF);
            }

            /// <summary>Appends a repeated gap byte to a GCR stream.</summary>
            /// <param name="output">The GCR output buffer.</param>
            /// <param name="count">The number of gap bytes to append.</param>
            private static void AppendGap(List<byte> output, int count)
            {
                for (int i = 0; i < count; i++)
                    output.Add(0x55);
            }

            /// <summary>Encodes raw 1541 sector bytes into 5-byte GCR groups.</summary>
            /// <param name="output">The GCR output buffer.</param>
            /// <param name="data">The raw bytes to encode.</param>
            private static void AppendGcr(List<byte> output, byte[] data)
            {
                for (int i = 0; i < data.Length; i += 4)
                {
                    byte b0 = data[i];
                    byte b1 = i + 1 < data.Length ? data[i + 1] : (byte)0;
                    byte b2 = i + 2 < data.Length ? data[i + 2] : (byte)0;
                    byte b3 = i + 3 < data.Length ? data[i + 3] : (byte)0;

                    ulong packed =
                        ((ulong)Gcr[b0 >> 4] << 35) |
                        ((ulong)Gcr[b0 & 0x0F] << 30) |
                        ((ulong)Gcr[b1 >> 4] << 25) |
                        ((ulong)Gcr[b1 & 0x0F] << 20) |
                        ((ulong)Gcr[b2 >> 4] << 15) |
                        ((ulong)Gcr[b2 & 0x0F] << 10) |
                        ((ulong)Gcr[b3 >> 4] << 5) |
                        Gcr[b3 & 0x0F];

                    output.Add((byte)(packed >> 32));
                    output.Add((byte)(packed >> 24));
                    output.Add((byte)(packed >> 16));
                    output.Add((byte)(packed >> 8));
                    output.Add((byte)packed);
                }
            }
        }

        private sealed class Via6522
        {
            private const byte IfrCa2 = 0x01;
            private const byte IfrCa1 = 0x02;
            private const byte IfrShift = 0x04;
            private const byte IfrCb2 = 0x08;
            private const byte IfrCb1 = 0x10;
            private const byte IfrTimer2 = 0x20;
            private const byte IfrTimer1 = 0x40;
            private const byte IfrIrq = 0x80;

            private byte portB = 0xFF;
            private byte portA = 0xFF;
            private byte ddrB;
            private byte ddrA;
            private byte shiftRegister;
            private byte acr;
            private byte pcr;
            private byte ifr;
            private byte ier;
            private ushort timer1Latch = 0xFFFF;
            private int timer1Counter = 0xFFFF;
            private bool timer1Running;
            private bool timer1HasInterrupted;
            private ushort timer2Latch = 0xFFFF;
            private int timer2Counter = 0xFFFF;
            private bool timer2Running;
            private bool timer2HasInterrupted;
            private bool ca1High = true;
            private bool ca2High = true;
            private bool cb1High = true;
            private bool cb2High = true;

            public bool DeviceDataRelease => DataOutputRelease;

            public bool DeviceClockRelease => (ddrB & 0x08) == 0 || (portB & 0x08) == 0;

            public bool DataOutputRelease => (ddrB & 0x02) == 0 || (portB & 0x02) == 0;

            public bool AtnAcknowledgeRelease => !AtnAcknowledgeDrivesLow(true);

            /// <summary>Gets whether the ATN acknowledge gate pulls DATA low for the supplied ATN line state.</summary>
            /// <param name="hostAtnRelease">Whether the C64 has released ATN.</param>
            public bool AtnAcknowledgeDrivesLow(bool hostAtnRelease)
            {
                if ((ddrB & 0x10) == 0)
                    return false;

                bool atnaSet = (portB & 0x10) != 0;
                return atnaSet == hostAtnRelease;
            }

            public byte PortBOutput => portB;

            public bool ByteReadyEnabled => (pcr & 0x0E) == 0x0E;

            public byte DataDirectionB => ddrB;

            public bool IrqAsserted => (ReadInterruptFlags() & IfrIrq) != 0;

            /// <summary>Resets VIA registers to their power-on defaults.</summary>
            public void Reset()
            {
                portB = 0xFF;
                portA = 0xFF;
                ddrB = 0x00;
                ddrA = 0x00;
                shiftRegister = 0x00;
                acr = 0x00;
                pcr = 0x00;
                ifr = 0x00;
                ier = 0x00;
                timer1Latch = 0xFFFF;
                timer1Counter = 0xFFFF;
                timer1Running = false;
                timer1HasInterrupted = false;
                timer2Latch = 0xFFFF;
                timer2Counter = 0xFFFF;
                timer2Running = false;
                timer2HasInterrupted = false;
                ca1High = true;
                ca2High = true;
                cb1High = true;
                cb2High = true;
            }

            /// <summary>Updates the VIA control input pins and raises edge-sensitive interrupt flags when configured edges occur.</summary>
            /// <param name="ca1High">The new CA1 input level.</param>
            /// <param name="cb1High">The new CB1 input level.</param>
            /// <param name="ca2High">The new CA2 input level.</param>
            /// <param name="cb2High">The new CB2 input level.</param>
            public void SetControlInputs(bool ca1High, bool cb1High, bool ca2High, bool cb2High)
            {
                SetEdgeFlag(this.ca1High, ca1High, (pcr & 0x01) != 0, IfrCa1);
                SetEdgeFlag(this.cb1High, cb1High, (pcr & 0x10) != 0, IfrCb1);
                if ((pcr & 0x0E) == 0x00 || (pcr & 0x0E) == 0x02)
                    SetEdgeFlag(this.ca2High, ca2High, (pcr & 0x04) != 0, IfrCa2);
                if ((pcr & 0xE0) == 0x00 || (pcr & 0xE0) == 0x20)
                    SetEdgeFlag(this.cb2High, cb2High, (pcr & 0x40) != 0, IfrCb2);

                this.ca1High = ca1High;
                this.cb1High = cb1High;
                this.ca2High = ca2High;
                this.cb2High = cb2High;
            }

            /// <summary>Advances VIA timers and raises timer interrupt flags on underflow.</summary>
            /// <param name="cycles">The number of elapsed drive CPU cycles.</param>
            public void Step(int cycles)
            {
                StepTimer1(cycles);
                StepTimer2(cycles);
            }

            /// <summary>Reads a VIA register, merging IEC input lines into port B.</summary>
            /// <param name="register">The low register index.</param>
            /// <param name="hostDataRelease">Whether the C64 has released DATA.</param>
            /// <param name="hostClockRelease">Whether the C64 has released CLOCK.</param>
            /// <param name="hostAtnRelease">Whether the C64 has released ATN.</param>
            public byte Read(byte register, bool hostDataRelease, bool hostClockRelease, bool hostAtnRelease)
            {
                bool busDataRelease = hostDataRelease && DataOutputRelease && !AtnAcknowledgeDrivesLow(hostAtnRelease);
                bool busClockRelease = hostClockRelease && DeviceClockRelease;
                byte portBInput = BuildIecPortBInput(busDataRelease, busClockRelease, hostAtnRelease);
                return Read(register, portAInput: 0xFF, portBInput);
            }

            /// <summary>Reads a VIA register with explicit port A and port B external input values.</summary>
            /// <param name="register">The low register index.</param>
            /// <param name="portAInput">The external input bits for port A.</param>
            /// <param name="portBInput">The external input bits for port B.</param>
            public byte Read(byte register, byte portAInput, byte portBInput)
            {
                switch (register & 0x0F)
                {
                    case 0x00:
                        ClearInterruptFlags((byte)(IfrCb1 | IfrCb2));
                        return ReadPort(portB, ddrB, portBInput);

                    case 0x01:
                    case 0x0F:
                        ClearInterruptFlags((byte)(IfrCa1 | IfrCa2));
                        return ReadPort(portA, ddrA, portAInput);

                    case 0x02:
                        return ddrB;

                    case 0x03:
                        return ddrA;

                    case 0x04:
                        ClearInterruptFlags(IfrTimer1);
                        return (byte)(timer1Counter & 0xFF);

                    case 0x05:
                        return (byte)((timer1Counter >> 8) & 0xFF);

                    case 0x06:
                        return (byte)(timer1Latch & 0xFF);

                    case 0x07:
                        return (byte)(timer1Latch >> 8);

                    case 0x08:
                        ClearInterruptFlags(IfrTimer2);
                        return (byte)(timer2Counter & 0xFF);

                    case 0x09:
                        return (byte)((timer2Counter >> 8) & 0xFF);

                    case 0x0A:
                        return shiftRegister;

                    case 0x0B:
                        return acr;

                    case 0x0C:
                        return pcr;

                    case 0x0D:
                        return ReadInterruptFlags();

                    case 0x0E:
                        return (byte)(ier | 0x80);

                    default:
                        return 0x00;
                }
            }

            /// <summary>Applies a drive-CPU write to the selected 6522 register, including timer and interrupt side effects.</summary>
            /// <param name="register">The low register index.</param>
            /// <param name="value">The value written by the drive CPU.</param>
            public void Write(byte register, byte value)
            {
                switch (register & 0x0F)
                {
                    case 0x00:
                        portB = value;
                        ClearInterruptFlags((byte)(IfrCb1 | IfrCb2));
                        break;

                    case 0x01:
                    case 0x0F:
                        portA = value;
                        ClearInterruptFlags((byte)(IfrCa1 | IfrCa2));
                        break;

                    case 0x02:
                        ddrB = value;
                        break;

                    case 0x03:
                        ddrA = value;
                        break;

                    case 0x04:
                        timer1Latch = (ushort)((timer1Latch & 0xFF00) | value);
                        break;

                    case 0x05:
                        timer1Latch = (ushort)((timer1Latch & 0x00FF) | (value << 8));
                        timer1Counter = timer1Latch;
                        timer1Running = true;
                        timer1HasInterrupted = false;
                        ClearInterruptFlags(IfrTimer1);
                        break;

                    case 0x06:
                        timer1Latch = (ushort)((timer1Latch & 0xFF00) | value);
                        break;

                    case 0x07:
                        timer1Latch = (ushort)((timer1Latch & 0x00FF) | (value << 8));
                        ClearInterruptFlags(IfrTimer1);
                        break;

                    case 0x08:
                        timer2Latch = (ushort)((timer2Latch & 0xFF00) | value);
                        break;

                    case 0x09:
                        timer2Latch = (ushort)((timer2Latch & 0x00FF) | (value << 8));
                        timer2Counter = timer2Latch;
                        timer2Running = true;
                        timer2HasInterrupted = false;
                        ClearInterruptFlags(IfrTimer2);
                        break;

                    case 0x0A:
                        shiftRegister = value;
                        ClearInterruptFlags(IfrShift);
                        break;

                    case 0x0B:
                        acr = value;
                        break;

                    case 0x0C:
                        pcr = value;
                        break;

                    case 0x0D:
                        ClearInterruptFlags((byte)(value & 0x7F));
                        break;

                    case 0x0E:
                        if ((value & 0x80) != 0)
                            ier |= (byte)(value & 0x7F);
                        else
                            ier &= (byte)~(value & 0x7F);
                        break;
                }
            }

            /// <summary>Advances Timer 1 and raises its interrupt flag on underflow.</summary>
            /// <param name="cycles">The number of elapsed drive CPU cycles.</param>
            private void StepTimer1(int cycles)
            {
                if (!timer1Running)
                    return;

                timer1Counter -= cycles;
                if (timer1Counter >= 0)
                    return;

                bool continuous = (acr & 0x40) != 0;
                if (continuous)
                {
                    do
                    {
                        timer1Counter += timer1Latch + 2;
                    }
                    while (timer1Counter < 0);
                    SetInterruptFlag(IfrTimer1);
                    timer1HasInterrupted = true;
                    return;
                }

                if (!timer1HasInterrupted)
                    SetInterruptFlag(IfrTimer1);
                timer1HasInterrupted = true;
                timer1Running = false;
            }

            /// <summary>Advances Timer 2 and raises its interrupt flag on underflow in timed mode.</summary>
            /// <param name="cycles">The number of elapsed drive CPU cycles.</param>
            private void StepTimer2(int cycles)
            {
                if (!timer2Running || (acr & 0x20) != 0)
                    return;

                timer2Counter -= cycles;
                if (timer2Counter >= 0)
                    return;

                if (!timer2HasInterrupted)
                    SetInterruptFlag(IfrTimer2);
                timer2HasInterrupted = true;
                timer2Running = false;
            }

            /// <summary>Builds port B input bits with a conservative IEC serial-port mapping.</summary>
            /// <param name="hostDataRelease">Whether the C64 has released DATA.</param>
            /// <param name="hostClockRelease">Whether the C64 has released CLOCK.</param>
            /// <param name="hostAtnRelease">Whether the C64 has released ATN.</param>
            private static byte BuildIecPortBInput(bool hostDataRelease, bool hostClockRelease, bool hostAtnRelease)
            {
                byte input = 0x00;
                if (!hostDataRelease)
                    input |= 0x01;
                if (!hostClockRelease)
                    input |= 0x04;
                if (!hostAtnRelease)
                    input |= 0x80;

                return input;
            }

            /// <summary>Raises an interrupt flag when an input transition matches the configured edge.</summary>
            /// <param name="oldHigh">The previous input level.</param>
            /// <param name="newHigh">The new input level.</param>
            /// <param name="positiveEdge">Whether the VIA is configured for a positive edge.</param>
            /// <param name="flag">The interrupt flag to set on a matching edge.</param>
            private void SetEdgeFlag(bool oldHigh, bool newHigh, bool positiveEdge, byte flag)
            {
                if (oldHigh == newHigh)
                    return;

                if ((positiveEdge && !oldHigh && newHigh) || (!positiveEdge && oldHigh && !newHigh))
                    SetInterruptFlag(flag);
            }

            /// <summary>Latches the selected 6522 IFR bits and refreshes the drive CPU IRQ line.</summary>
            /// <param name="flags">The interrupt flag mask to set.</param>
            private void SetInterruptFlag(byte flags)
            {
                ifr |= (byte)(flags & 0x7F);
            }

            /// <summary>Clears the selected 6522 IFR bits and refreshes the drive CPU IRQ line.</summary>
            /// <param name="flags">The interrupt flag mask to clear.</param>
            private void ClearInterruptFlags(byte flags)
            {
                ifr &= (byte)~(flags & 0x7F);
            }

            /// <summary>Reads IFR with bit 7 reflecting enabled pending interrupts.</summary>
            private byte ReadInterruptFlags()
            {
                byte pending = (byte)(ifr & 0x7F);
                return (pending & ier) != 0 ? (byte)(pending | IfrIrq) : pending;
            }

            /// <summary>Combines output-latch and external input bits according to the VIA data-direction register.</summary>
            /// <param name="port">The VIA output latch.</param>
            /// <param name="ddr">The VIA data-direction register.</param>
            /// <param name="input">The externally supplied input bits.</param>
            private static byte ReadPort(byte port, byte ddr, byte input)
            {
                return (byte)((port & ddr) | (input & ~ddr));
            }
        }
    }
}
