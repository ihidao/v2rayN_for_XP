using System;
using System.Net;

namespace v2rayN.Base
{
    // Compatibility WebClient used by the 4.20 Windows XP build.
    class WebClientEx : WebClient
    {
        public int Timeout { get; set; }

        public WebClientEx(int timeout = 3000)
        {
            Timeout = timeout;
        }

        protected override WebRequest GetWebRequest(Uri address)
        {
            HttpWebRequest request = (HttpWebRequest)base.GetWebRequest(address);
            request.Timeout = Timeout;
            request.ReadWriteTimeout = Timeout;

            request.ServicePoint.BindIPEndPointDelegate = (servicePoint, remoteEndPoint, retryCount) =>
            {
                if (remoteEndPoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                    return new IPEndPoint(IPAddress.IPv6Any, 0);
                return new IPEndPoint(IPAddress.Any, 0);
            };

            return request;
        }
    }
}
