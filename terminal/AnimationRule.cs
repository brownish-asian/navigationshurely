using navigationshurely.models;
using System;
using System.Linq;

namespace navigationshurely.terminal
{
    /// <summary>Connects a navigation mode to a visual animation.</summary>
    public sealed class AnimationRule : Data
    {
        private static readonly string[] Effects =
        {
            "fade", "pulse", "zoom", "slide-left", "slide-right", "bounce", "rotate"
        };

        public string Target { get; }
        public string Trigger { get; }
        public string Effect { get; }
        public int DurationMs { get; }

        public AnimationRule(string target, string trigger, string effect, int durationMs)
            : base(BuildName(target, trigger))
        {
            if (string.IsNullOrWhiteSpace(effect))
                throw new ArgumentException("An animation effect is required.", nameof(effect));

            Target = target.Trim();
            Trigger = trigger.Trim().ToLowerInvariant();
            Effect = effect.Trim().ToLowerInvariant();

            if (Trigger != "all" && !Enum.GetNames(typeof(State)).Any(name =>
                    name.Equals(Trigger, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"Unknown animation trigger '{trigger}'.", nameof(trigger));

            if (!Effects.Contains(Effect, StringComparer.Ordinal))
                throw new ArgumentException($"Unknown animation effect '{effect}'.", nameof(effect));

            if (durationMs < 50 || durationMs > 10000)
                throw new ArgumentOutOfRangeException(nameof(durationMs), "Animation duration must be between 50 and 10000 milliseconds.");

            DurationMs = durationMs;
        }

        public override string Info =>
            $"Target={Target}\nTrigger={Trigger}\nEffect={Effect}\nDurationMs={DurationMs}";

        private static string BuildName(string target, string trigger)
        {
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("An animation target is required.", nameof(target));
            if (string.IsNullOrWhiteSpace(trigger))
                throw new ArgumentException("An animation trigger is required.", nameof(trigger));
            return $"{target.Trim()}__{trigger.Trim().ToLowerInvariant()}";
        }
    }
}
