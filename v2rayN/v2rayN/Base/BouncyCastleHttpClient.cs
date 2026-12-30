using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace v2rayN.Base
{
    /// <summary>
    /// HTTP/HTTPS transport for subscription downloads.
    /// TLS is provided by BouncyCastle and does not use Windows Schannel.
    /// The HTTP proxy path supports HTTP CONNECT, which is the path used by
    /// v2rayN's local HTTP inbound.
    /// </summary>
    internal static class BouncyCastleHttpClient
    {
        private const int DefaultTimeout = 30000;
        private const int MaxRedirects = 5;
        private const int MaxHeaderBytes = 65536;
        private const int MaxBodyBytes = 20 * 1024 * 1024;

        public static Task<string> DownloadStringAsync(string address, WebProxy proxy, string userAgent, int timeout)
        {
            return Task.Factory.StartNew(
                () => DownloadString(address, proxy, userAgent, timeout > 0 ? timeout : DefaultTimeout),
                CancellationToken.None,
                TaskCreationOptions.None,
                TaskScheduler.Default);
        }

        private static string DownloadString(string address, WebProxy proxy, string userAgent, int timeout)
        {
            Uri uri = new Uri(address);
            for (int redirect = 0; ; redirect++)
            {
                HttpResponse response = Send(uri, proxy, userAgent, timeout);
                if (response.StatusCode == 301 || response.StatusCode == 302 ||
                    response.StatusCode == 303 || response.StatusCode == 307 ||
                    response.StatusCode == 308)
                {
                    string location;
                    if (redirect >= MaxRedirects || !response.Headers.TryGetValue("Location", out location))
                        throw new WebException("Too many redirects or redirect without Location header.");

                    Uri next = new Uri(uri, location);
                    if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps)
                        throw new WebException("Unsupported subscription redirect scheme: " + next.Scheme);
                    if (uri.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                        throw new WebException("Refusing an HTTPS-to-HTTP subscription redirect.");
                    uri = next;
                    continue;
                }

                if (response.StatusCode < 200 || response.StatusCode >= 300)
                    throw new WebException("HTTP " + response.StatusCode + " " + response.ReasonPhrase);

                byte[] body = response.Body;
                string contentEncoding;
                if (response.Headers.TryGetValue("Content-Encoding", out contentEncoding))
                {
                    if (contentEncoding.IndexOf("gzip", StringComparison.OrdinalIgnoreCase) >= 0)
                        body = Decompress(body, true);
                    else if (contentEncoding.IndexOf("deflate", StringComparison.OrdinalIgnoreCase) >= 0)
                        body = Decompress(body, false);
                }

                string contentType;
                if (response.Headers.TryGetValue("Content-Type", out contentType))
                {
                    string charset = GetCharset(contentType);
                    if (!String.IsNullOrEmpty(charset))
                    {
                        try { return Encoding.GetEncoding(charset).GetString(body); }
                        catch { }
                    }
                }
                return Encoding.UTF8.GetString(body);
            }
        }

        private static HttpResponse Send(Uri uri, WebProxy proxy, string userAgent, int timeout)
        {
            string host = uri.Host;
            int port = uri.IsDefaultPort ? (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80) : uri.Port;
            bool useTls = uri.Scheme == Uri.UriSchemeHttps;
            TcpClient tcp = null;
            TlsClientProtocol tls = null;
            Stream stream = null;

            try
            {
                string connectHost = host;
                int connectPort = port;
                Uri proxyUri = null;
                if (proxy != null && proxy.Address != null)
                {
                    proxyUri = proxy.Address;
                    connectHost = proxyUri.Host;
                    connectPort = proxyUri.Port;
                }

                tcp = ConnectTcp(connectHost, connectPort, timeout);
                tcp.ReceiveTimeout = timeout;
                tcp.SendTimeout = timeout;
                stream = tcp.GetStream();

                if (useTls && proxyUri != null)
                    EstablishConnectTunnel(stream, proxy, proxyUri, host, port);

                if (useTls)
                {
                    TlsCrypto crypto = new BcTlsCrypto(new SecureRandom());
                    tls = new TlsClientProtocol(stream, stream);
                    tls.Connect(new SubscriptionTlsClient(crypto, host));
                    stream = tls.Stream;
                }

                string path = String.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
                string requestTarget = (!useTls && proxyUri != null) ? uri.AbsoluteUri : path;
                StringBuilder request = new StringBuilder();
                request.Append("GET ").Append(requestTarget).Append(" HTTP/1.1\r\n");
                request.Append("Host: ").Append(host);
                if (!uri.IsDefaultPort) request.Append(":").Append(port);
                request.Append("\r\n");
                request.Append("Connection: close\r\n");
                request.Append("Accept: */*\r\n");
                request.Append("Accept-Encoding: gzip, deflate\r\n");
                if (!String.IsNullOrEmpty(userAgent))
                    request.Append("User-Agent: ").Append(userAgent).Append("\r\n");
                if (!String.IsNullOrEmpty(uri.UserInfo))
                {
                    string credentials = Uri.UnescapeDataString(uri.UserInfo);
                    request.Append("Authorization: Basic ").Append(
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials))).Append("\r\n");
                }
                request.Append("\r\n");

                byte[] requestBytes = Encoding.ASCII.GetBytes(request.ToString());
                stream.Write(requestBytes, 0, requestBytes.Length);
                stream.Flush();

                return ReadResponse(stream);
            }
            finally
            {
                if (tls != null)
                {
                    try { tls.Close(); }
                    catch { }
                }
                else if (stream != null)
                {
                    try { stream.Dispose(); }
                    catch { }
                }
                if (tcp != null)
                    tcp.Close();
            }
        }

        private static TcpClient ConnectTcp(string host, int port, int timeout)
        {
            IPAddress literal;
            IPAddress[] addresses;
            if (IPAddress.TryParse(host, out literal))
            {
                addresses = new IPAddress[] { literal };
            }
            else
            {
                IAsyncResult dns = Dns.BeginGetHostAddresses(host, null, null);
                try
                {
                    if (!dns.AsyncWaitHandle.WaitOne(timeout))
                        throw new TimeoutException("DNS lookup timed out: " + host);
                    addresses = Dns.EndGetHostAddresses(dns);
                }
                finally
                {
                    dns.AsyncWaitHandle.Close();
                }
            }

            // Prefer IPv4 for legacy Windows installations, but retain IPv6 support.
            List<IPAddress> ordered = new List<IPAddress>();
            foreach (IPAddress address in addresses)
                if (address.AddressFamily == AddressFamily.InterNetwork)
                    ordered.Add(address);
            foreach (IPAddress address in addresses)
                if (address.AddressFamily != AddressFamily.InterNetwork)
                    ordered.Add(address);

            Exception lastError = null;
            foreach (IPAddress address in ordered)
            {
                TcpClient candidate = null;
                try
                {
                    candidate = new TcpClient(address.AddressFamily);
                    IAsyncResult connect = candidate.BeginConnect(address, port, null, null);
                    try
                    {
                        if (!connect.AsyncWaitHandle.WaitOne(timeout))
                            throw new TimeoutException("TCP connection timed out: " + address);
                        candidate.EndConnect(connect);
                    }
                    finally
                    {
                        connect.AsyncWaitHandle.Close();
                    }
                    return candidate;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (candidate != null)
                        candidate.Close();
                }
            }

            if (lastError != null)
                throw new WebException("Unable to connect to " + host + ":" + port, lastError);
            throw new WebException("DNS returned no usable addresses for " + host);
        }

        private static void EstablishConnectTunnel(Stream stream, WebProxy proxy, Uri proxyUri, string host, int port)
        {
            StringBuilder request = new StringBuilder();
            request.Append("CONNECT ").Append(host).Append(":").Append(port).Append(" HTTP/1.1\r\n");
            request.Append("Host: ").Append(host).Append(":").Append(port).Append("\r\n");
            ICredentials credentials = proxy.Credentials;
            if (credentials != null)
            {
                NetworkCredential credential = credentials.GetCredential(proxyUri, "Basic");
                if (credential != null)
                {
                    string value = credential.UserName + ":" + credential.Password;
                    request.Append("Proxy-Authorization: Basic ").Append(
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(value))).Append("\r\n");
                }
            }
            request.Append("\r\n");
            byte[] bytes = Encoding.ASCII.GetBytes(request.ToString());
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();

            string status = ReadLine(stream);
            if (status == null || status.IndexOf(" 200 ", StringComparison.Ordinal) < 0)
                throw new WebException("HTTP proxy CONNECT failed: " + status);
            while (true)
            {
                string line = ReadLine(stream);
                if (String.IsNullOrEmpty(line)) break;
            }
        }

        private static HttpResponse ReadResponse(Stream stream)
        {
            string statusLine = ReadLine(stream);
            if (String.IsNullOrEmpty(statusLine))
                throw new IOException("Empty HTTP response.");

            string[] statusParts = statusLine.Split(new char[] { ' ' }, 3);
            if (statusParts.Length < 2)
                throw new IOException("Invalid HTTP status line: " + statusLine);

            int statusCode;
            if (!Int32.TryParse(statusParts[1], out statusCode))
                throw new IOException("Invalid HTTP status code: " + statusLine);

            HttpResponse response = new HttpResponse();
            response.StatusCode = statusCode;
            response.ReasonPhrase = statusParts.Length > 2 ? statusParts[2] : String.Empty;
            response.Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            int headerBytes = statusLine.Length;
            while (true)
            {
                string line = ReadLine(stream);
                if (line == null) throw new IOException("Unexpected end of HTTP headers.");
                headerBytes += line.Length + 2;
                if (headerBytes > MaxHeaderBytes) throw new IOException("HTTP headers are too large.");
                if (line.Length == 0) break;
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    string name = line.Substring(0, colon).Trim();
                    string value = line.Substring(colon + 1).Trim();
                    string old;
                    if (response.Headers.TryGetValue(name, out old))
                        response.Headers[name] = old + ", " + value;
                    else
                        response.Headers.Add(name, value);
                }
            }

            string transferEncoding;
            string contentLength;
            if (response.Headers.TryGetValue("Transfer-Encoding", out transferEncoding) &&
                transferEncoding.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                response.Body = ReadChunkedBody(stream);
            }
            else if (response.Headers.TryGetValue("Content-Length", out contentLength))
            {
                int length;
                if (!Int32.TryParse(contentLength, out length) || length < 0 || length > MaxBodyBytes)
                    throw new IOException("Invalid or excessive Content-Length.");
                response.Body = ReadExactly(stream, length);
            }
            else
            {
                response.Body = ReadToEnd(stream, MaxBodyBytes);
            }
            return response;
        }

        private static byte[] ReadChunkedBody(Stream stream)
        {
            using (MemoryStream output = new MemoryStream())
            {
                while (true)
                {
                    string line = ReadLine(stream);
                    if (line == null) throw new IOException("Unexpected end of chunked response.");
                    int semicolon = line.IndexOf(';');
                    string sizeText = (semicolon >= 0 ? line.Substring(0, semicolon) : line).Trim();
                    int size;
                    if (!Int32.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber,
                        System.Globalization.CultureInfo.InvariantCulture, out size) || size < 0)
                        throw new IOException("Invalid HTTP chunk size.");
                    if (size == 0)
                    {
                        while (true)
                        {
                            string trailer = ReadLine(stream);
                            if (String.IsNullOrEmpty(trailer)) break;
                        }
                        break;
                    }
                    if (output.Length + size > MaxBodyBytes)
                        throw new IOException("Subscription response is too large.");
                    byte[] chunk = ReadExactly(stream, size);
                    output.Write(chunk, 0, chunk.Length);
                    ReadExactly(stream, 2);
                }
                return output.ToArray();
            }
        }

        private static string ReadLine(Stream stream)
        {
            using (MemoryStream line = new MemoryStream())
            {
                int previous = -1;
                while (line.Length <= MaxHeaderBytes)
                {
                    int value = stream.ReadByte();
                    if (value < 0)
                    {
                        if (line.Length == 0) return null;
                        break;
                    }
                    if (previous == 13 && value == 10)
                    {
                        byte[] bytes = line.ToArray();
                        return Encoding.ASCII.GetString(bytes, 0, Math.Max(0, bytes.Length - 1));
                    }
                    line.WriteByte((byte)value);
                    previous = value;
                }
                throw new IOException("HTTP line is too long.");
            }
        }

        private static byte[] ReadExactly(Stream stream, int length)
        {
            byte[] buffer = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int read = stream.Read(buffer, offset, length - offset);
                if (read <= 0) throw new EndOfStreamException();
                offset += read;
            }
            return buffer;
        }

        private static byte[] ReadToEnd(Stream stream, int limit)
        {
            using (MemoryStream output = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > limit)
                        throw new IOException("Subscription response is too large.");
                    output.Write(buffer, 0, read);
                }
                return output.ToArray();
            }
        }

        private static byte[] Decompress(byte[] input, bool gzip)
        {
            using (MemoryStream source = new MemoryStream(input))
            using (Stream decoder = gzip ? (Stream)new GZipStream(source, CompressionMode.Decompress) :
                new DeflateStream(source, CompressionMode.Decompress))
            using (MemoryStream output = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int read;
                while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > MaxBodyBytes)
                        throw new IOException("Decompressed subscription response is too large.");
                    output.Write(buffer, 0, read);
                }
                return output.ToArray();
            }
        }

        private static string GetCharset(string contentType)
        {
            string[] parts = contentType.Split(';');
            for (int i = 1; i < parts.Length; i++)
            {
                string part = parts[i].Trim();
                if (part.StartsWith("charset=", StringComparison.OrdinalIgnoreCase))
                    return part.Substring(8).Trim().Trim('"', '\'');
            }
            return null;
        }

        private sealed class HttpResponse
        {
            public int StatusCode;
            public string ReasonPhrase;
            public Dictionary<string, string> Headers;
            public byte[] Body;
        }

        private sealed class SubscriptionTlsClient : DefaultTlsClient
        {
            private readonly string _host;

            public SubscriptionTlsClient(TlsCrypto crypto, string host) : base(crypto)
            {
                _host = host;
            }

            public override ProtocolVersion[] GetProtocolVersions()
            {
                return new ProtocolVersion[] { ProtocolVersion.TLSv12 };
            }

            protected override IList<ServerName> GetSniServerNames()
            {
                if (String.IsNullOrEmpty(_host) || IPAddress.TryParse(_host, out _))
                    return null;
                return new List<ServerName>
                {
                    new ServerName(NameType.host_name, Encoding.ASCII.GetBytes(_host))
                };
            }

            public override TlsAuthentication GetAuthentication()
            {
                return new SubscriptionTlsAuthentication(_host);
            }
        }

        private sealed class SubscriptionTlsAuthentication : ServerOnlyTlsAuthentication
        {
            private readonly string _host;

            public SubscriptionTlsAuthentication(string host)
            {
                _host = host;
            }

            public override void NotifyServerCertificate(TlsServerCertificate serverCertificate)
            {
                TlsCertificate[] certificates = serverCertificate.Certificate.GetCertificateList();
                if (certificates == null || certificates.Length == 0)
                    throw new IOException("The HTTPS server did not provide a certificate.");

                List<X509Certificate2> parsed = new List<X509Certificate2>();
                try
                {
                    for (int i = 0; i < certificates.Length; i++)
                        parsed.Add(new X509Certificate2(certificates[i].GetEncoded()));

                    X509Certificate2 leaf = parsed[0];
                    string dnsName = leaf.GetNameInfo(X509NameType.DnsName, false);
                    if (!MatchesHost(_host, dnsName))
                        throw new IOException("The HTTPS certificate does not match host: " + _host);

                    X509Chain chain = new X509Chain();
                    try
                    {
                        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                        chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
                        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
                        for (int i = 1; i < parsed.Count; i++)
                            chain.ChainPolicy.ExtraStore.Add(parsed[i]);

                        if (!chain.Build(leaf))
                        {
                            // Older Windows versions can report NotSignatureValid for
                            // signatures that BouncyCastle supports. Retry only this one
                            // failure with BouncyCastle, while still requiring a trusted
                            // Windows root and a valid signature at every chain link.
                            if (!ValidateChainWithBouncyCastle(chain))
                            {
                                StringBuilder errors = new StringBuilder();
                                foreach (X509ChainStatus status in chain.ChainStatus)
                                {
                                    if (errors.Length > 0) errors.Append("; ");
                                    errors.Append(status.Status.ToString());
                                }
                                throw new IOException("HTTPS certificate chain validation failed: " + errors);
                            }
                        }
                    }
                    finally
                    {
                        chain.Reset();
                    }
                }
                finally
                {
                    foreach (X509Certificate2 certificate in parsed)
                        certificate.Reset();
                }
            }

            private static bool ValidateChainWithBouncyCastle(X509Chain chain)
            {
                if (chain == null || chain.ChainElements == null || chain.ChainElements.Count == 0)
                    return false;

                // Do not override expiry, name, usage, revocation, or trust errors.
                X509ChainStatus[] statuses = chain.ChainStatus;
                if (statuses == null || statuses.Length == 0)
                    return false;
                foreach (X509ChainStatus status in statuses)
                {
                    if ((status.Status & ~X509ChainStatusFlags.NotSignatureValid) != 0 ||
                        (status.Status & X509ChainStatusFlags.NotSignatureValid) == 0)
                        return false;
                }

                int count = chain.ChainElements.Count;
                Org.BouncyCastle.X509.X509Certificate[] bcCertificates =
                    new Org.BouncyCastle.X509.X509Certificate[count];
                Org.BouncyCastle.X509.X509CertificateParser parser =
                    new Org.BouncyCastle.X509.X509CertificateParser();

                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        byte[] raw = chain.ChainElements[i].Certificate.RawData;
                        bcCertificates[i] = parser.ReadCertificate(raw);
                        if (bcCertificates[i] == null)
                            return false;
                    }

                    // Verify each certificate with the public key of its issuer.
                    // The final element is the trust anchor and is not self-verified.
                    for (int i = 0; i < count - 1; i++)
                    {
                        if (!bcCertificates[i].IssuerDN.Equivalent(bcCertificates[i + 1].SubjectDN))
                            return false;
                        bcCertificates[i].Verify(bcCertificates[i + 1].GetPublicKey());
                    }

                    // A cryptographically valid chain is not sufficient by itself:
                    // its final certificate must already be trusted by Windows.
                    X509Certificate2 root = chain.ChainElements[count - 1].Certificate;
                    return IsTrustedRoot(root, StoreName.Root, StoreLocation.CurrentUser) ||
                        IsTrustedRoot(root, StoreName.Root, StoreLocation.LocalMachine);
                }
                catch
                {
                    return false;
                }
            }

            private static bool IsTrustedRoot(X509Certificate2 certificate, StoreName storeName,
                StoreLocation storeLocation)
            {
                X509Store store = new X509Store(storeName, storeLocation);
                try
                {
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                    foreach (X509Certificate2 trusted in store.Certificates)
                    {
                        if (String.Equals(trusted.Thumbprint, certificate.Thumbprint,
                            StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
                catch
                {
                    // An inaccessible store cannot establish trust.
                }
                finally
                {
                    try { store.Close(); }
                    catch { }
                }
                return false;
            }

            private static bool MatchesHost(string host, string certificateName)
            {
                if (String.IsNullOrEmpty(host) || String.IsNullOrEmpty(certificateName))
                    return false;

                host = host.TrimEnd('.').ToLowerInvariant();
                certificateName = certificateName.TrimEnd('.').ToLowerInvariant();
                if (String.Equals(host, certificateName, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (certificateName.StartsWith("*.", StringComparison.Ordinal))
                {
                    string suffix = certificateName.Substring(1);
                    return host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                        host.IndexOf('.') == host.Length - suffix.Length;
                }
                return false;
            }
        }
    }
}
