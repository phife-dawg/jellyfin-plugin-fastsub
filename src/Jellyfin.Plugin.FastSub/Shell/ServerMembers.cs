using System;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.FastSub.Shell;

/// <summary>
/// Whether the running server still has everything the plugin was compiled against. <see cref="ServerCode"/> recognises
/// the server's private code; this is about the public types and members the plugin uses itself, on a server that may be
/// newer than the one it was built for.
/// </summary>
internal static class ServerMembers
{
    /// <summary>
    /// Looks up every type and member of other assemblies that the plugin refers to, and throws if one is missing or no
    /// longer public. (A protected one passes: the plugin calls one, the constructor of its base class.) Without this, that
    /// would show up as an error during a request: harmless, because the request goes on to the server's own encoder, but
    /// reported again and again.
    /// </summary>
    /// <returns>How many were found (tests).</returns>
    internal static int Require()
    {
        Module module = typeof(ServerMembers).Module;
        using PEReader image = ServerCode.Open(module);
        MetadataReader metadata = image.GetMetadataReader();
        int found = 0;
        foreach (TypeReferenceHandle handle in metadata.TypeReferences)
        {
            Type type = module.ResolveType(MetadataTokens.GetToken(handle));
            if (!type.IsVisible)
            {
                throw new TypeAccessException(type.FullName);
            }

            found++;
        }

        foreach (MemberReferenceHandle handle in metadata.MemberReferences)
        {
            MemberReference reference = metadata.GetMemberReference(handle);
            MemberInfo? member;
            try
            {
                member = module.ResolveMember(MetadataTokens.GetToken(handle));
            }
            catch (Exception ex) when (ex is ArgumentException or BadImageFormatException)
            {
                // The answer for a member of a generic type that can only be named inside the plugin's own generic code...
                if (ex is not ArgumentOutOfRangeException && reference.Parent.Kind == HandleKind.TypeSpecification)
                {
                    continue;
                }

                // ...and for a field that does not exist.
                throw new MissingMemberException("not found: " + metadata.GetString(reference.Name));
            }

            if (member is null || (member.Module != module && !IsAccessible(member)))
            {
                throw new MemberAccessException("not accessible: " + metadata.GetString(reference.Name));
            }

            found++;
        }

        // A method the server has added to the interface, with a body of its own: the interface's body would answer calls that
        // are meant for the server's encoder. (One without a body never gets here. The server cannot load the plugin's types
        // then, marks the plugin as not supported and does not call the registrator.)
        Type encoder = typeof(ISubtitleEncoder);
        RequireImplemented(encoder);
        foreach (Type inherited in encoder.GetInterfaces())
        {
            RequireImplemented(inherited);
        }

        return found;
    }

    private static void RequireImplemented(Type contract)
    {
        foreach (MethodInfo target in typeof(FastSubtitleEncoder).GetInterfaceMap(contract).TargetMethods)
        {
            if (target.DeclaringType is null || target.DeclaringType.IsInterface)
            {
                throw new MissingMethodException(nameof(FastSubtitleEncoder), target.Name);
            }
        }
    }

    private static bool IsAccessible(MemberInfo member)
    {
        bool open = member switch
        {
            MethodBase method => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly,
            FieldInfo field => field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly,
            _ => true,
        };

        // The generic type itself: List<T> stays public when T is a type of the plugin.
        Type? owner = member.DeclaringType;
        if (owner is not null && owner.IsGenericType)
        {
            owner = owner.GetGenericTypeDefinition();
        }

        return open && (owner is null || owner.HasElementType || owner.IsVisible);
    }
}
