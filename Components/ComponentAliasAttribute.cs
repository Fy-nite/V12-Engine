using System;

namespace V12.Components
{
    /// <summary>
    /// Extra names a component answers to when WorldML resolves
    /// <c>type="..."</c>. Use it when a component is renamed but saved worlds
    /// still contain the old name. Resolution prefers the current type name;
    /// aliases only fill the gap.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
    public sealed class ComponentAliasAttribute : Attribute
    {
        public string Name { get; }

        public ComponentAliasAttribute(string name)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
        }
    }
}
