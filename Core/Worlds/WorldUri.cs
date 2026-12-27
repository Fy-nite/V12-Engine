using System;
using System.Text;
using V12.Core.Core.Interfaces;

namespace V12.Core
{
    /// <summary>
    /// Address of a world, or of something inside one. Mirrors the way content is
    /// addressed elsewhere in V12 (v12://, shader://), but resolves against the
    /// live world list instead of an asset store:
    /// <code>
    /// world://{worldKey}
    /// world://{worldKey}/entity/{elementKey}
    /// world://{worldKey}/entity/{elementKey}/component/{componentId}/property/{propertyName}
    /// </code>
    /// <para>
    /// <c>worldKey</c> is a world <see cref="Guid"/> (canonical and stable across
    /// renames), a world name, or the aliases <c>@focused</c> / <c>@persistent</c>.
    /// The name form follows renames because resolution reads the live
    /// <see cref="World.WorldName"/>; store the id form when the reference must
    /// outlive a rename. <c>v12world://</c> is accepted as an alias on parse and is
    /// always written back as <c>world://</c>.
    /// </para>
    /// <para>
    /// A <see cref="WorldUri"/> is only syntax: it never resolves, moves or tracks
    /// anything by itself. Resolution lives in <see cref="WorldManager"/> and is a
    /// pure read.
    /// </para>
    /// </summary>
    public sealed class WorldUri : IEquatable<WorldUri>
    {
        /// <summary>Canonical scheme written by <see cref="ToString"/>.</summary>
        public const string Scheme = "world://";

        /// <summary>Accepted alias scheme; folded into <see cref="Scheme"/> on output.</summary>
        public const string AliasScheme = "v12world://";

        public const string FocusedAlias = "@focused";
        public const string PersistentAlias = "@persistent";

        /// <summary>Decoded world key: Guid text, world name, or an alias.</summary>
        public string WorldKey { get; }

        /// <summary>Decoded element key (numeric id or Guid uid), or null for a world-only URI.</summary>
        public string? ElementKey { get; }

        /// <summary>Component scope segment, when present.</summary>
        public string? ComponentKey { get; }

        /// <summary>Property name for the binding form, when present.</summary>
        public string? PropertyName { get; }

        public WorldUri(string worldKey, string? elementKey = null, string? componentKey = null, string? propertyName = null)
        {
            if (string.IsNullOrWhiteSpace(worldKey))
                throw new ArgumentException("A world URI needs a non-empty world key.", nameof(worldKey));
            if (propertyName != null && (elementKey == null || componentKey == null))
                throw new ArgumentException("A property URI needs an entity and component segment.", nameof(propertyName));

            WorldKey = worldKey;
            ElementKey = elementKey;
            ComponentKey = componentKey;
            PropertyName = propertyName;
        }

        /// <summary>True when this URI addresses the focused world alias.</summary>
        public bool IsFocusedAlias => string.Equals(WorldKey, FocusedAlias, StringComparison.OrdinalIgnoreCase);

        /// <summary>True when this URI addresses the persistent world alias.</summary>
        public bool IsPersistentAlias => string.Equals(WorldKey, PersistentAlias, StringComparison.OrdinalIgnoreCase);

        /// <summary>True when this URI names a world and nothing inside it.</summary>
        public bool IsWorldOnly => ElementKey == null;

        /// <summary>The world key as a Guid, when it is one.</summary>
        public Guid? WorldId => Guid.TryParse(WorldKey, out var id) ? id : null;

        /// <summary>The element key as a numeric element id, when it is one.</summary>
        public long? ElementId => long.TryParse(ElementKey, out var id) ? id : null;

        /// <summary>The element key as a stable element Uid, when it is one.</summary>
        public Guid? ElementUid => Guid.TryParse(ElementKey, out var id) ? id : null;

        /// <summary>Canonical URI for a world, addressed by its stable id.</summary>
        public static WorldUri ForWorld(World world)
        {
            ArgumentNullException.ThrowIfNull(world);
            return new WorldUri(world.Id.ToString("N"));
        }

        /// <summary>URI for a world addressed by its current name (follows renames).</summary>
        public static WorldUri ForWorldName(string worldName)
            => new(string.IsNullOrWhiteSpace(worldName) ? throw new ArgumentException("World name is required.", nameof(worldName)) : worldName);

        /// <summary>The <c>@focused</c> alias URI.</summary>
        public static WorldUri ForFocusedWorld() => new(FocusedAlias);

        /// <summary>The <c>@persistent</c> alias URI.</summary>
        public static WorldUri ForPersistentWorld() => new(PersistentAlias);

        /// <summary>URI for an element: prefers the stable Uid and falls back to the live id.</summary>
        public static WorldUri ForElement(World world, IWorldElement element)
        {
            ArgumentNullException.ThrowIfNull(world);
            ArgumentNullException.ThrowIfNull(element);
            string elementKey = element.Uid != Guid.Empty ? element.Uid.ToString("D") : element.Id.ToString();
            return new WorldUri(world.Id.ToString("N"), elementKey);
        }

        public static WorldUri Parse(string uri)
        {
            if (!TryParse(uri, out var parsed))
                throw new ArgumentException(
                    $"Invalid world URI: '{uri}'. Expected world://{{world}}[/entity/{{element}}[/component/{{id}}/property/{{name}}]].",
                    nameof(uri));
            return parsed;
        }

        public static bool TryParse(string? uri, out WorldUri parsed)
        {
            parsed = null!;
            if (string.IsNullOrWhiteSpace(uri)) return false;

            string text = uri.Trim();
            int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
            if (schemeEnd <= 0) return false;

            string scheme = text.Substring(0, schemeEnd);
            if (!string.Equals(scheme, "world", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(scheme, "v12world", StringComparison.OrdinalIgnoreCase))
                return false;

            string rest = text.Substring(schemeEnd + 3).Trim('/');
            if (rest.Length == 0) return false;

            string[] parts = rest.Split('/');
            string worldKey = Decode(parts[0]);
            if (worldKey.Length == 0) return false;

            if (parts.Length == 1)
            {
                parsed = new WorldUri(worldKey);
                return true;
            }

            // Forms: world-only (1 part), world + entity (3 parts), or the full
            // binding tail entity + component + property (7 parts). A component
            // segment is only meaningful together with a property name.
            if (parts.Length != 3 && parts.Length != 7) return false;
            if (!string.Equals(parts[1], "entity", StringComparison.OrdinalIgnoreCase)) return false;

            string elementKey = Decode(parts[2]);
            if (elementKey.Length == 0) return false;

            string? componentKey = null;
            string? propertyName = null;

            if (parts.Length == 7)
            {
                if (!string.Equals(parts[3], "component", StringComparison.OrdinalIgnoreCase)) return false;
                componentKey = Decode(parts[4]);
                if (componentKey.Length == 0) return false;
                if (!string.Equals(parts[5], "property", StringComparison.OrdinalIgnoreCase)) return false;
                propertyName = Decode(parts[6]);
                if (propertyName.Length == 0) return false;
            }

            parsed = new WorldUri(worldKey, elementKey, componentKey, propertyName);
            return true;
        }

        public override string ToString()
        {
            var builder = new StringBuilder();
            builder.Append(Scheme).Append(Escape(WorldKey));
            if (ElementKey != null)
            {
                builder.Append("/entity/").Append(Escape(ElementKey));
                if (ComponentKey != null)
                    builder.Append("/component/").Append(Escape(ComponentKey));
                if (PropertyName != null)
                    builder.Append("/property/").Append(Escape(PropertyName));
            }
            return builder.ToString();
        }

        public bool Equals(WorldUri? other)
            => other != null &&
               string.Equals(WorldKey, other.WorldKey, StringComparison.Ordinal) &&
               string.Equals(ElementKey, other.ElementKey, StringComparison.Ordinal) &&
               string.Equals(ComponentKey, other.ComponentKey, StringComparison.Ordinal) &&
               string.Equals(PropertyName, other.PropertyName, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is WorldUri other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(WorldKey),
                ElementKey == null ? 0 : StringComparer.Ordinal.GetHashCode(ElementKey),
                ComponentKey == null ? 0 : StringComparer.Ordinal.GetHashCode(ComponentKey),
                PropertyName == null ? 0 : StringComparer.Ordinal.GetHashCode(PropertyName));

        /// <summary>
        /// Escape every character that is not URL-path safe. Keeps '@' literal so
        /// the doc aliases read as <c>@focused</c>.
        /// </summary>
        private static string Escape(string segment)
        {
            var builder = new StringBuilder(segment.Length);
            foreach (char c in segment)
            {
                bool safe = c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'
                    or '-' or '_' or '.' or '~' or '@';
                if (safe)
                {
                    builder.Append(c);
                }
                else
                {
                    foreach (byte b in Encoding.UTF8.GetBytes(c.ToString()))
                        builder.Append('%').Append(b.ToString("X2"));
                }
            }
            return builder.ToString();
        }

        private static string Decode(string segment)
        {
            try { return Uri.UnescapeDataString(segment); }
            catch { return segment; }
        }
    }
}
