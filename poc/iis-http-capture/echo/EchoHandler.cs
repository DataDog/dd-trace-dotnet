using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Web;

namespace CaptureEcho
{
    // Reads the whole request body, returns its SHA-256 in X-Body-Sha256 and the byte count in the body.
    public class EchoHandler : IHttpHandler
    {
        public bool IsReusable { get { return true; } }

        public void ProcessRequest(HttpContext c)
        {
            long n = 0;
            string sha;
            using (var h = SHA256.Create())
            using (var s = c.Request.InputStream)
            {
                var buf = new byte[8192];
                int r;
                while ((r = s.Read(buf, 0, buf.Length)) > 0) { h.TransformBlock(buf, 0, r, null, 0); n += r; }
                h.TransformFinalBlock(new byte[0], 0, 0);
                var sb = new StringBuilder();
                foreach (var x in h.Hash) sb.Append(x.ToString("x2"));
                sha = sb.ToString();
            }
            c.Response.ContentType = "text/plain";
            c.Response.AddHeader("X-Body-Sha256", sha);
            c.Response.Write("echo method=" + c.Request.HttpMethod + " bodyBytes=" + n);
        }
    }
}
