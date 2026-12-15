using System;
using System.Collections.Generic;

namespace linker.discovery
{
    public sealed class DiscoveryProtocolHandlerMdns : IDiscoveryProtocolHandler
    {
        // 走共享 _socket（0.0.0.0:5353）收发：源端口天然是 5353，满足 RFC 6762 5.5；
        // LAN 侧应答按 key 匹配回投，不再绑 lanIp:5353 去抢本机其它进程的 mDNS。
        public bool ReceiveLanResponsesOnForwardSockets => false;

        public int GetQueryKeys(DiscoveryProtocolInfo protocol, ReadOnlySpan<byte> payload, ICollection<string> keys)
        {
            return DiscoveryProtocolHandlerDnsLike.GetQueryKeys(payload, keys, "mdns");
        }

        public int GetResponseKeys(DiscoveryProtocolInfo protocol, ReadOnlySpan<byte> payload, ICollection<string> keys)
        {
            return DiscoveryProtocolHandlerDnsLike.GetResponseKeys(payload, keys, "mdns");
        }

        public ReadOnlyMemory<byte> RewritePayload(
            DiscoveryProtocolRewriteContext context,
            ReadOnlyMemory<byte> payload,
            out bool rewritten)
        {
            byte[]? next = DiscoveryProtocolPayloadRewriteHelper.RewriteDnsLikeAddresses(context, payload, rewriteNbRecords: false);
            rewritten = next is not null;
            return next ?? payload;
        }
    }
}
