using System;
using System.Collections.Generic;
using System.Linq;

namespace ADDIN.Commands
{
    internal static class CheckHoleRoundSlotRowMatcher
    {
        private const double MinimumPitchM = 0.005;
        private const double PitchToleranceM = 0.0005;
        private const double MinimumOverlapFraction = 0.60;

        // Station arrays are ordered along the same assembly axis. Each anchor
        // is a previously validated pair; -1 means its endpoint is off this row.
        internal static IEnumerable<(int Round, int Slot)> Match(double[] rounds, double[] slots,
            IEnumerable<(int Round, int Slot)> anchors)
        {
            if (!TryReadPitch(rounds, out _) || !TryReadPitch(slots, out double slotPitch))
                yield break;
            double overlap = Math.Min(rounds[rounds.Length - 1], slots[slots.Length - 1]) - Math.Max(rounds[0], slots[0]);
            double shorterSpan = Math.Min(rounds[rounds.Length - 1] - rounds[0], slots[slots.Length - 1] - slots[0]);
            if (overlap < shorterSpan * MinimumOverlapFraction)
                yield break;

            var covered = anchors.Where(pair => pair.Round >= 0 || pair.Slot >= 0)
                .OrderBy(pair => pair.Round).ToArray();
            if (covered.Length < 2 || covered.Any(pair => pair.Round < 0 || pair.Slot < 0))
                yield break;
            int roundDelta = covered[covered.Length - 1].Round - covered[0].Round;
            int slotDelta = covered[covered.Length - 1].Slot - covered[0].Slot;
            // Each round station can address every n-th slot, leaving interleaved slots free.
            if (roundDelta <= 0 || slotDelta <= 0 || slotDelta % roundDelta != 0)
                yield break;
            int stride = slotDelta / roundDelta;
            int origin = covered[0].Slot - stride * covered[0].Round;
            if (covered.Any(pair => pair.Slot != origin + stride * pair.Round))
                yield break;

            for (int round = 0; round < rounds.Length; round++)
            {
                int slot = origin + round * stride;
                if (slot >= 0 && slot < slots.Length && Math.Abs(rounds[round] - slots[slot]) < slotPitch * .5)
                    yield return (round, slot);
            }
        }

        private static bool TryReadPitch(double[] stations, out double pitch)
        {
            pitch = 0;
            if (stations.Length < 3) return false;
            pitch = (stations[stations.Length - 1] - stations[0]) / (stations.Length - 1);
            if (pitch < MinimumPitchM) return false;
            for (int i = 1; i < stations.Length; i++)
                if (Math.Abs(stations[i] - stations[i - 1] - pitch) > PitchToleranceM) return false;
            return true;
        }
    }
}
