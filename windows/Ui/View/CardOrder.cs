// SPDX-License-Identifier: GPL-3.0-only
using System;

namespace _1RM.View;

internal static class CardOrder
{
    // Adjacent cards always exchange places. Otherwise insert on the indicated side
    // of the target, accounting for the source being removed before insertion.
    internal static int DropIndex(int from, int target, bool afterHalf)
    {
        if (from < 0 || target < 0) return -1;
        if (Math.Abs(from - target) <= 1) return target;
        return target + (afterHalf ? 1 : 0) - (from < target ? 1 : 0);
    }
}
