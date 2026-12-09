using System;
using System.Collections.Generic;
using System.Linq;

namespace TcHmiLogixDriver.Logix
{
    sealed record TargetConfig(string targetAddress, string targetSlot, int timeout = 1000, string[]? tagSelector = null, int maxConcurrentOperations = 8)
    {
        // The synthesized record equality compares tagSelector by reference; compare its contents instead.
        // null and empty select the same thing (everything), so they are equal.
        public bool Equals(TargetConfig? other)
        {
            if (other is null)
                return false;
            if (ReferenceEquals(this, other))
                return true;

            return targetAddress == other.targetAddress
                && targetSlot == other.targetSlot
                && timeout == other.timeout
                && maxConcurrentOperations == other.maxConcurrentOperations
                && (tagSelector ?? []).SequenceEqual(other.tagSelector ?? []);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(targetAddress);
            hash.Add(targetSlot);
            hash.Add(timeout);
            hash.Add(maxConcurrentOperations);
            foreach (var selector in tagSelector ?? [])
                hash.Add(selector);
            return hash.ToHashCode();
        }
    }

    sealed class LogixDriverConfig : IEquatable<LogixDriverConfig>
    {
        public LogixDriverConfig(IReadOnlyDictionary<string, TargetConfig>? targets = null)
        {
            Targets = targets ?? new Dictionary<string, TargetConfig>();
        }

        // read-only so equality can't change after the instance is compared or published
        public IReadOnlyDictionary<string, TargetConfig> Targets { get; }

        public bool Equals(LogixDriverConfig? other)
        {
            if (other is null)
                return false;
            if (ReferenceEquals(this, other))
                return true;
            if (Targets.Count != other.Targets.Count)
                return false;

            foreach (var (name, target) in Targets)
            {
                if (!other.Targets.TryGetValue(name, out var otherTarget) || !Equals(target, otherTarget))
                    return false;
            }
            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as LogixDriverConfig);

        // order-independent, like the dictionary comparison above
        public override int GetHashCode()
        {
            var hash = 0;
            foreach (var (name, target) in Targets)
                hash ^= HashCode.Combine(name, target);
            return hash;
        }
    }
}
