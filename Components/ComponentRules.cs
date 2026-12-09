using System;
using System.Collections.Concurrent;
using System.Reflection;
using V12.Core.Core.Interfaces;

namespace V12.Components
{
    /// <summary>
    /// Attachment rules that apply to every path that adds a component to an
    /// element: the concrete <see cref="V12.Core.Element.AddComponent"/>, the
    /// <see cref="IWorldElement.AddComponent"/> default, and therefore WorldML and
    /// network sync.
    /// </summary>
    public static class ComponentRules
    {
        private static readonly ComponentEntryAttribute NoEntry = new("NONE", "");
        private static readonly ConcurrentDictionary<Type, ComponentEntryAttribute> Entries = new();

        private static ComponentEntryAttribute? EntryFor(Type type)
        {
            var entry = Entries.GetOrAdd(type,
                static t => t.GetCustomAttribute<ComponentEntryAttribute>() ?? NoEntry);
            return ReferenceEquals(entry, NoEntry) ? null : entry;
        }

        /// <summary>
        /// Rejects a component whose <see cref="ComponentEntryAttribute.ExclusiveGroup"/>
        /// is already occupied on the element. Unlike
        /// <see cref="ComponentEntryAttribute.SingleInstance"/> this compares across
        /// different types, so "one of Walk, Fly, Seat" or "one player rig or one
        /// legacy motor" is enforceable before the scene runs.
        /// </summary>
        /// <exception cref="InvalidOperationException">The group already has an occupant.</exception>
        public static void EnsureExclusiveGroup(IWorldElement element, IComponent component)
        {
            ArgumentNullException.ThrowIfNull(element);
            ArgumentNullException.ThrowIfNull(component);

            var entry = EntryFor(component.GetType());
            if (entry is null || string.IsNullOrWhiteSpace(entry.ExclusiveGroup))
                return;

            var components = element.Components;
            if (components is null)
                return;

            foreach (var existing in components)
            {
                if (ReferenceEquals(existing, component))
                    continue;

                var other = EntryFor(existing.GetType());
                if (other is null || string.IsNullOrWhiteSpace(other.ExclusiveGroup))
                    continue;

                if (!string.Equals(other.ExclusiveGroup, entry.ExclusiveGroup, StringComparison.OrdinalIgnoreCase))
                    continue;

                throw new InvalidOperationException(
                    $"Component '{component.GetType().Name}' cannot be added to element '{element.Name}': " +
                    $"'{existing.GetType().Name}' already occupies exclusive group '{entry.ExclusiveGroup}'.");
            }
        }

        /// <summary>
        /// The exclusive group a component claims, or null when it claims none.
        /// Used by the Add Component menu and by tooling that wants to explain a
        /// rejection before attempting the add.
        /// </summary>
        public static string? ExclusiveGroupOf(IComponent component)
        {
            ArgumentNullException.ThrowIfNull(component);
            return EntryFor(component.GetType())?.ExclusiveGroup;
        }
    }
}
