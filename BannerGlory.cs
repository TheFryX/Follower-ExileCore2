using System;

namespace Follower;

// Unknown readings leave the existing cooldown, aura and retry checks in control.
internal readonly record struct BannerGlory(float Current, int Required, int Maximum)
{
    internal bool Known => Required > 0;
    internal bool Insufficient => Known && Current < Required;

    internal static BannerGlory Validate(float current, int required, int maximum)
    {
        if (required <= 0 || maximum < required || !float.IsFinite(current) ||
            current < 0 || current > maximum) return default;
        return new(current, required, maximum);
    }

    internal string Display => Known ? $"{(int)Current}/{Maximum}" : "?";
}
