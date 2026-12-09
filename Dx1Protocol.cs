using System;
using System.Diagnostics;
using System.IO;

namespace Dx1Volume
{
    internal static class Dx1Protocol
    {
        // TOPPING Home's DX1 II output-state command. Windows prepends report ID 0.
        private const int OutputStateCommand = 0x810A;
        private const int StateFrameCount = 12;
        private const int ReadTimeoutMs = 800;

        internal static OutputState ReadOutput(HidDevice device)
        {
            device.Write(EncodeReport(0x10, 1, 1, 0));
            var elapsed = Stopwatch.StartNew();
            var buffer = new byte[HidDevice.ReportLength];
            var fields = new int[StateFrameCount + 1];
            int nextIndex = 1;

            while (elapsed.ElapsedMilliseconds < ReadTimeoutMs)
            {
                int remaining = Math.Max(1, ReadTimeoutMs - (int)elapsed.ElapsedMilliseconds);
                if (device.Read(buffer, remaining) != buffer.Length)
                    continue;

                int offset = buffer[1] == 0x22 ? 1 : 2;
                if (buffer[0] != 0 || buffer[offset] != 0x22 || buffer[offset + 1] != 0x33
                    || buffer[offset + 13] != 0x66 || buffer[offset + 14] != 0x77
                    || buffer[offset + 3] != StateFrameCount
                    || (buffer[offset + 5] << 8 | buffer[offset + 6]) != OutputStateCommand)
                    continue;

                int index = buffer[offset + 4];
                if (index == 1)
                    nextIndex = 1;
                if (index != nextIndex)
                    continue;

                fields[index] = buffer[offset + 7] << 24 | buffer[offset + 8] << 16
                    | buffer[offset + 9] << 8 | buffer[offset + 10];
                if (index == StateFrameCount)
                    return new OutputState(fields);
                nextIndex++;
            }
            throw new TimeoutException("Timed out waiting for the DX1 II output state.");
        }

        internal static void WriteOutput(HidDevice device, VolumeChange change)
        {
            device.Write(EncodeReport(0x20, StateFrameCount, change.Index, change.Value));
        }

        internal static byte[] EncodeReport(byte operation, int total, int index, int value)
        {
            return new byte[]
            {
                0, 0x22, 0x33, operation, (byte)total, (byte)index,
                OutputStateCommand >> 8, OutputStateCommand & 255,
                (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value,
                0, 0, 0x66, 0x77, 0
            };
        }
    }

    internal struct VolumeChange
    {
        internal readonly int Index;
        internal readonly int Value;

        internal VolumeChange(int index, int value)
        {
            Index = index;
            Value = value;
        }
    }

    internal sealed class OutputState
    {
        private const int Headphones = 3;
        private const int LineOut = 4;
        private const int BothAnalog = 5;
        private const int Optical = 6;
        private const int MuteBits = 7;
        private const int Maximum = 990; // Tenths of a dB above -99 dB.
        private const int FineStepThreshold = 890; // -10 dB.
        private readonly int[] fields;
        private readonly int analogOutput;
        private readonly bool hasOptical;
        private readonly bool linked;
        private readonly bool opticalTarget;

        internal OutputState(int[] fields)
        {
            this.fields = fields;
            int flags = fields[2];
            int analogMask = flags & 3;
            analogOutput = analogMask == 2 ? Headphones : analogMask == 1 ? LineOut : BothAnalog;
            hasOptical = (flags & 4) != 0;
            FixedVolume = (flags & 8) != 0;
            linked = (flags & 16) != 0 && hasOptical && analogMask != 0 && !FixedVolume;
            opticalTarget = analogMask == 0 || (hasOptical && (flags & 32) != 0);

            if ((fields[1] & 255) != 2 || (flags & 7) == 0 || (fields[MuteBits] & ~3) != 0)
                throw new InvalidDataException("Unrecognized DX1 II output state.");
            for (int i = Headphones; i <= Optical; i++)
                if (fields[i] < 0 || fields[i] > Maximum)
                    throw new InvalidDataException("DX1 II volume is outside the expected range.");
        }

        internal bool FixedVolume { get; private set; }

        internal VolumeChange ForKey(VolumeKey key, int steps = 1)
        {
            if (key == VolumeKey.Mute)
                return ToggleMute();
            if (FixedVolume)
                return default(VolumeChange);

            // The firmware offsets the optical level when the analog level changes in linked mode.
            int target = opticalTarget && !linked ? Optical : analogOutput;
            int targetLevel = fields[target];
            int current = linked ? Math.Max(targetLevel, fields[Optical]) : targetLevel;
            int lowest = linked ? Math.Min(targetLevel, fields[Optical]) : targetLevel;
            int minimum = current - lowest;
            int level = current;
            int direction = key == VolumeKey.Up ? 1 : -1;
            for (int i = 0; i < steps; i++)
            {
                bool coarse = level < FineStepThreshold || (level == FineStepThreshold && direction < 0);
                int next = Math.Max(minimum, RoundLevel(level + direction * (coarse ? 10 : 5)));
                if (next == level)
                    break;
                level = next;
            }
            int delta = level - current;

            return delta == 0 ? default(VolumeChange) : new VolumeChange(target, targetLevel + delta);
        }

        private VolumeChange ToggleMute()
        {
            int current = fields[MuteBits];
            if (linked)
                return new VolumeChange(MuteBits, current == 0 ? 3 : 0);

            if (FixedVolume)
            {
                int active = ((fields[2] & 3) != 0 ? 1 : 0) | (hasOptical ? 2 : 0);
                return new VolumeChange(MuteBits, (current & active) == active ? current & ~active : current | active);
            }
            return new VolumeChange(MuteBits, current ^ (opticalTarget ? 2 : 1));
        }

        private static int RoundLevel(int level)
        {
            level = Math.Max(0, Math.Min(Maximum, level));
            if (level <= FineStepThreshold)
                return ((level + 5) / 10) * 10;
            if (level < 895)
                return FineStepThreshold;
            return ((level + 2) / 5) * 5;
        }
    }
}
