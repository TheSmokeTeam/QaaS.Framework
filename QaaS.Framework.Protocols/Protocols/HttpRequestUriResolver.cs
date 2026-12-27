using System.Text;
using System.Text.RegularExpressions;
using QaaS.Framework.SDK.Session.MetaDataObjects;

namespace QaaS.Framework.Protocols.Protocols;

internal static partial class HttpRequestUriResolver
{
    internal static string JoinRoute(Uri baseAddress, string route)
    {
        if (
            route.StartsWith("//", StringComparison.Ordinal)
            || route.Contains('\\')
            || (!route.StartsWith('/') && Uri.TryCreate(route, UriKind.Absolute, out _))
        )
            throw new ArgumentException(
                "HTTP Route must be a path, not an authority or absolute URI. Use Http.Uri to change the destination.",
                nameof(route)
            );

        var suffixIndex = route.AsSpan().IndexOfAny('?', '#');
        var path = suffixIndex < 0 ? route : route[..suffixIndex];
        var suffix = suffixIndex < 0 ? string.Empty : route[suffixIndex..];
        if (!suffix.StartsWith('?'))
            suffix = baseAddress.Query + suffix;
        return baseAddress.GetLeftPart(UriPartial.Authority)
            + (
                path.Length == 0
                    ? baseAddress.AbsolutePath
                    : baseAddress.AbsolutePath.TrimEnd('/') + "/" + path.TrimStart('/')
            )
            + suffix;
    }

    internal static Uri Resolve(Uri baseAddress, string fallback, Http? metadata)
    {
        Uri uri;
        if (metadata?.Uri is { IsAbsoluteUri: true } absolute)
            uri = absolute;
        else if (metadata?.Uri is { } relative)
        {
            var directory = new UriBuilder(baseAddress)
            {
                Path = baseAddress.AbsolutePath.TrimEnd('/') + "/",
            };
            uri = new Uri(directory.Uri, relative);
        }
        else
        {
            var destination = metadata?.Route is { } route
                ? JoinRoute(baseAddress, route)
                : fallback;
            // Skip the expression entirely for literal routes.
            if (destination.Contains('{'))
                destination = ExpandPath(destination, metadata);
            uri = new Uri(destination, UriKind.Absolute);
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException(
                "HTTP destination must use http or https.",
                nameof(metadata)
            );

        if (metadata?.QueryParameters is not { Count: > 0 } query)
            return uri;
        var builder = new UriBuilder(uri);
        var parameters = new StringBuilder(builder.Query, 64);
        foreach (var (key, value) in query)
        {
            if (parameters.Length > 0)
                parameters.Append('&');
            parameters.Append(Uri.EscapeDataString(key)).Append('=');
            if (value is null)
                throw new ArgumentException($"HTTP query parameter '{key}' cannot be null.", nameof(metadata));
            parameters.Append(Uri.EscapeDataString(value));
        }
        builder.Query = parameters.ToString();
        return builder.Uri;
    }

    private static string ExpandPath(string destination, Http? metadata)
    {
        var pathStart = destination.IndexOf(
            '/',
            destination.IndexOf("://", StringComparison.Ordinal) + 3
        );
        if (pathStart < 0)
            return destination;

        var path = destination.AsSpan(pathStart);
        var suffix = path.IndexOfAny('?', '#');
        if (suffix >= 0)
            path = path[..suffix];

        // Match only the path. Copy literal text, including the original query and
        // fragment, directly from the destination without materializing each piece.
        StringBuilder? expanded = null;
        var cursor = 0;
        foreach (var token in Placeholder().EnumerateMatches(path))
        {
            var name = path.Slice(token.Index + 1, token.Length - 2).ToString();
            if (metadata?.PathParameters is null
                || !metadata.PathParameters.TryGetValue(name, out var value)
                || value is null)
                throw new ArgumentException($"Missing HTTP path parameter '{name}'.", nameof(metadata));

            if (value is "." or "..")
                throw new ArgumentException($"HTTP path parameter '{name}' cannot be a dot segment.", nameof(metadata));

            var start = pathStart + token.Index;
            expanded ??= new StringBuilder(destination.Length);
            expanded.Append(destination, cursor, start - cursor).Append(Uri.EscapeDataString(value));
            cursor = start + token.Length;
        }

        return expanded == null
            ? destination
            : expanded.Append(destination.AsSpan(cursor)).ToString();
    }

    [GeneratedRegex(@"\{[^{}]+\}")]
    private static partial Regex Placeholder();
}
