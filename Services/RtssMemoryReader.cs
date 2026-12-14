using System;
using System.IO;
using System.IO.MemoryMappedFiles;

namespace EveCommandCenter.Services;

/// <summary>
/// Reads current Framerate via the RTSS instance's Shared Memory (RTSSSharedMemoryV2).
/// Parses the RTSS_SHARED_MEMORY header and loops app entries matching by PID.
/// </summary>
public static class RtssMemoryReader
{
    private const string MapName = "RTSSSharedMemoryV2";
    private const uint Signature = 0x52545353; // 'RTSS' in ASCII packed by MSVC

    /// <summary>
    /// Gets the current frame rate for all running processes managed by RTSS.
    /// Returns an empty dictionary if RTSS is not running.
    /// </summary>
    internal static double CalculateFps(uint start, uint end, uint frames, uint frameTime)
    {
        uint elapsed = unchecked(end - start);
        if (elapsed > 0 && elapsed <= 60000 && frames > 0) return 1000.0 * frames / elapsed;
        return frameTime > 0 ? 1000000.0 / frameTime : 0;
    }

    public static System.Collections.Generic.Dictionary<int, double> GetAllFps()
    {
        var result = new System.Collections.Generic.Dictionary<int, double>();

        try
        {
            using var mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
            using var accessor = mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);

            // Read Signature
            uint sig = accessor.ReadUInt32(0);
            if (sig != Signature) return result;
            
            // Read App array offsets
            uint appEntrySize = accessor.ReadUInt32(8);
            uint appArrOffset = accessor.ReadUInt32(12);
            uint appArrSize = accessor.ReadUInt32(16); // max entries

            if (appEntrySize < 284 || appArrOffset > accessor.Capacity || appArrSize > 65536 || (ulong)appArrOffset + (ulong)appEntrySize * appArrSize > (ulong)accessor.Capacity) return result;
            for (int i = 0; i < appArrSize; i++)
            {
                long entryOffset = (long)appArrOffset + (long)i * appEntrySize;
                
                uint pid = accessor.ReadUInt32(entryOffset);
                if (pid > 0)
                {
                    uint frameTime = accessor.ReadUInt32(entryOffset + 280);
                    // Prefer the measured interval average over the last frame duration.
                    uint time0 = accessor.ReadUInt32(entryOffset + 268);
                    uint time1 = accessor.ReadUInt32(entryOffset + 272);
                    uint frames = accessor.ReadUInt32(entryOffset + 276);
                    
                    result[(int)pid] = CalculateFps(time0, time1, frames, frameTime);
                }
            }
        }
        catch (FileNotFoundException)
        {
            // RTSS is not running or map not created
        }
        catch
        {
            // Permission or format errors
        }

        return result;
    }
}
