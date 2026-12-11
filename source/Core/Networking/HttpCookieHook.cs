using System.Collections.Generic;

namespace ZonderqOS.SystemCore.Networking
{
    /// <summary>
    /// What HttpStreamClient tells a cookie store about one request (one redirect hop).
    /// The contract between the HTTP client (connections, framing) and the browser's
    /// cookie jar: the client calls the store, it never parses or keeps cookies itself.
    /// </summary>
    public sealed class HttpRequestInfo
    {
        /// <summary>"http" or "https".</summary>
        public string Scheme;
        /// <summary>Host name in lower case, without port (an IP literal stays as given).</summary>
        public string Host;
        public int Port;
        /// <summary>The request path only: starts with '/', no query, no fragment.</summary>
        public string Path;
        /// <summary>"GET" or "POST".</summary>
        public string Method;
        /// <summary>True for https (Secure cookies may be sent and set).</summary>
        public bool IsSecure;
        /// <summary>
        /// Host of the top-level page this request is made for (from HttpDownloadOptions.SiteForCookies);
        /// for the top-level navigation itself, its own host. The store decides "third party" from it.
        /// </summary>
        public string SiteForCookies;
        /// <summary>True when this request loads the page itself (address bar, link, form), false for its subresources.</summary>
        public bool IsTopLevelNavigation;
        /// <summary>0 for the first request, 1.. for the requests that follow redirects.</summary>
        public int RedirectHop;
    }

    /// <summary>
    /// A cookie store HttpStreamClient consults on every hop when HttpDownloadOptions.Cookies is set.
    /// Implementations must be thread-safe (page, style sheet and image loads run on different threads)
    /// and must bound their own memory.
    /// </summary>
    public interface IHttpCookieStore
    {
        /// <summary>The value of the Cookie header for this request ("a=1; b=2"), or null for none. Must not contain CR or LF.</summary>
        string GetCookieHeader(HttpRequestInfo request);

        /// <summary>
        /// Every Set-Cookie header of the response to this request, in order, unjoined (each list item is one
        /// header value). Called for every response with headers, redirects included, before the next hop.
        /// </summary>
        void StoreResponseCookies(HttpRequestInfo request, IReadOnlyList<string> setCookieHeaders);
    }
}
