namespace CombatAI
{
    internal static unsafe class NativeCacheAdmission
    {
        internal const int EntrySize = 0x3c, Slots = 16;

        internal static bool Restore(byte* cache, int count, int hint, int current, float adjusted)
        {
            if (cache == null || count <= 0 || count > Slots) return false;
            int slot = 0;
            while (slot < count)
            {
                byte* record = cache + slot * EntrySize;
                if (*(int*)record == hint && *(float*)(record + 8) == float.MaxValue) break;
                slot++;
            }
            if (slot == count) return false;
            byte* saved = stackalloc byte[EntrySize];
            byte* first = cache + slot * EntrySize;
            // Restore even if the record cannot be moved.
            *(float*)(first + 8) = adjusted;
            int end = count;
            if (count == Slots && *(int*)(cache + (count - 1) * EntrySize) == current && current != hint) end--;
            int destination = slot;
            while (destination + 1 < end && *(float*)(cache + (destination + 1) * EntrySize + 8) > adjusted)
                destination++;
            if (destination == slot) return true;
            System.Buffer.MemoryCopy(first, saved, EntrySize, EntrySize);
            for (int i = slot; i < destination; i++)
                System.Buffer.MemoryCopy(cache + (i + 1) * EntrySize, cache + i * EntrySize, EntrySize, EntrySize);
            System.Buffer.MemoryCopy(saved, cache + destination * EntrySize, EntrySize, EntrySize);
            return true;
        }
    }
}
