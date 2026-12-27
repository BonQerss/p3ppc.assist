namespace p3ppc.assist;

internal static class SkillList
{
    internal const int Capacity = 8;

    internal static bool Matches(ReadOnlySpan<short> built, int builtCount, ReadOnlySpan<short> native, int nativeCount)
    {
        if (builtCount != nativeCount || builtCount < 0 || builtCount > Capacity)
        {
            return false;
        }

        return built.Slice(0, builtCount).SequenceEqual(native.Slice(0, nativeCount));
    }

    internal static int IndexOf(ReadOnlySpan<short> list, int count, short skill)
    {
        if (count < 0 || count > Capacity)
        {
            return -1;
        }

        return list.Slice(0, count).IndexOf(skill);
    }

    internal static string Describe(ReadOnlySpan<short> list, int count)
    {
        if (count <= 0 || count > Capacity)
        {
            return $"(count {count})";
        }

        return string.Join(",", list.Slice(0, count).ToArray());
    }
}
