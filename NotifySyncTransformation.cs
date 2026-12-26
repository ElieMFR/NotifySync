using System;

namespace NotifySync
{
    /// <summary>
    /// Static callback class invoked by File Transformation plugin
    /// to inject the NotifySync client script into index.html.
    /// </summary>
    public static class NotifySyncTransformation
    {
        // Deferred: the page does not wait on the server for the bell before showing Jellyfin.
        internal const string ScriptTag = "<script defer src=\"/NotifySync/client.js\"></script>";

        /// <summary>
        /// Called by File Transformation via reflection.
        /// Injects the client.js script tag before &lt;/body&gt;.
        /// </summary>
        /// <param name="payload">The file contents payload.</param>
        /// <returns>The modified HTML string.</returns>
        public static string Transform(FileTransformationPayload payload)
        {
            if (string.IsNullOrEmpty(payload.Contents))
            {
                return payload.Contents;
            }

            // Already injected, or added by hand in either form: return as-is
            if (payload.Contents.Contains("src=\"/NotifySync/client.js\"", StringComparison.OrdinalIgnoreCase))
            {
                return payload.Contents;
            }

            int bodyIndex = payload.Contents.IndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (bodyIndex < 0)
            {
                return payload.Contents;
            }

            return payload.Contents.Insert(bodyIndex, "    " + ScriptTag + "\n");
        }
    }
}
