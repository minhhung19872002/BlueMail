#!/usr/bin/env python3
"""Checks, from a machine outside the server's network, what the provider and DNS must have in place before BlueMail
goes live (docs/14 sections 3 and 4): A/MX/SPF/DMARC/TLS-RPT/SRV records, PTR, and the mail ports.

    python scripts/preflight.py mail.bluestar.com.vn 14.225.83.93 [--resolver 1.1.1.1] [--dkim-selector bm2026]

Standard library only (its own small DNS client over UDP). Exit code 0 when every required check passes.
"""
import argparse
import random
import socket
import ssl
import struct
import sys

TYPES = {"A": 1, "MX": 15, "TXT": 16, "PTR": 12, "SRV": 33, "AAAA": 28, "CNAME": 5}


def encode_name(name):
    out = b""
    for label in name.rstrip(".").split("."):
        out += bytes([len(label)]) + label.encode("ascii")
    return out + b"\0"


def read_name(msg, pos):
    labels, jumped, end = [], False, pos
    while True:
        n = msg[pos]
        if n & 0xC0 == 0xC0:
            if not jumped:
                end = pos + 2
            pos, jumped = ((n & 0x3F) << 8) | msg[pos + 1], True
            continue
        if n == 0:
            return ".".join(labels), (end if jumped else pos + 1)
        labels.append(msg[pos + 1:pos + 1 + n].decode("ascii", "replace"))
        pos += 1 + n


def query(resolver, name, rtype):
    """Answers of one type as strings ([] when none); raises on network errors."""
    qid = random.randrange(65536)
    packet = struct.pack(">HHHHHH", qid, 0x0100, 1, 0, 0, 0) + encode_name(name) + struct.pack(">HH", TYPES[rtype], 1)
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        s.settimeout(5)
        s.sendto(packet, (resolver, 53))
        msg, _ = s.recvfrom(4096)
    if msg[2] & 0x02:  # truncated: ask again over TCP
        with socket.create_connection((resolver, 53), timeout=5) as t:
            t.sendall(struct.pack(">H", len(packet)) + packet)
            size = struct.unpack(">H", recv_exact(t, 2))[0]
            msg = recv_exact(t, size)
    _, _, qd, an, _, _ = struct.unpack(">HHHHHH", msg[:12])
    pos = 12
    for _ in range(qd):
        _, pos = read_name(msg, pos)
        pos += 4
    answers = []
    for _ in range(an):
        _, pos = read_name(msg, pos)
        t, _, _, length = struct.unpack(">HHIH", msg[pos:pos + 10])
        pos += 10
        data = msg[pos:pos + length]
        if t == TYPES[rtype]:
            if t == 1:
                answers.append(socket.inet_ntoa(data))
            elif t == 28:
                answers.append(socket.inet_ntop(socket.AF_INET6, data))
            elif t == 15:
                answers.append(f"{struct.unpack('>H', data[:2])[0]} {read_name(msg, pos + 2)[0]}")
            elif t == 16:
                parts, i = [], 0
                while i < len(data):
                    parts.append(data[i + 1:i + 1 + data[i]].decode("utf-8", "replace"))
                    i += 1 + data[i]
                answers.append("".join(parts))
            elif t == 33:
                prio, weight, port = struct.unpack(">HHH", data[:6])
                answers.append(f"{prio} {weight} {port} {read_name(msg, pos + 6)[0]}")
            else:
                answers.append(read_name(msg, pos)[0])
        pos += length
    return answers


def recv_exact(sock, n):
    buf = b""
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("closed")
        buf += chunk
    return buf


def banner(host, ip, port, implicit_tls, starttls):
    """The first line the server says (after TLS when implicit), or the error."""
    try:
        raw = socket.create_connection((ip, port), timeout=8)
    except OSError as e:
        return False, f"no connection ({e.__class__.__name__})"
    try:
        sock = raw
        if implicit_tls:
            ctx = ssl.create_default_context()
            sock = ctx.wrap_socket(raw, server_hostname=host)
        sock.settimeout(8)
        first = sock.recv(512).decode("ascii", "replace").splitlines()
        line = first[0] if first else "(closed without a greeting)"
        if starttls and line.startswith("220"):
            sock.sendall(b"EHLO preflight.invalid\r\n")
            ehlo = b""
            while not ehlo.endswith(b"\r\n") or not any(x.startswith(b"250 ") for x in ehlo.split(b"\r\n")):
                ehlo += sock.recv(4096)
            if b"STARTTLS" not in ehlo.upper():
                return False, line + " (no STARTTLS)"
            sock.sendall(b"STARTTLS\r\n")
            sock.recv(512)
            ssl.create_default_context().wrap_socket(sock, server_hostname=host).close()
            return True, line + " + STARTTLS certificate valid for " + host
        return True, line + (" (certificate valid for " + host + ")" if implicit_tls else "")
    except ssl.SSLError as e:
        return False, f"TLS: {e.reason or e}"
    except OSError as e:
        return False, f"{e.__class__.__name__}: {e}"
    finally:
        raw.close()


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("domain", help="platform/mail domain, e.g. mail.bluestar.com.vn")
    ap.add_argument("ip", help="the server's public IPv4 address")
    ap.add_argument("--resolver", default="1.1.1.1")
    ap.add_argument("--dkim-selector", help="check <selector>._domainkey (shown in Admin -> Domains after deployment)")
    a = ap.parse_args()
    d, ip, r = a.domain.rstrip(".").lower(), a.ip, a.resolver
    mx_host = "mx." + d
    results = []

    def check(name, ok, detail, required=True):
        results.append((ok, required))
        print(f"[{'OK  ' if ok else ('FAIL' if required else 'WAIT')}] {name}: {detail}")

    def lookup(name, rtype):
        try:
            return query(r, name, rtype)
        except OSError as e:
            return [f"(error {e.__class__.__name__})"]

    print(f"Checking {d} on {ip} via resolver {r}\n")
    for host in [d, mx_host, "smtp." + d, "imap." + d, "mta-sts." + d, "autoconfig." + d, "autodiscover." + d]:
        got = lookup(host, "A")
        check(f"A {host}", got == [ip], ", ".join(got) or "missing")
    got = lookup(d, "AAAA")
    check(f"no AAAA {d}", not got, ", ".join(got) or "none (good: no IPv6 mail)")
    got = lookup(d, "MX")
    check(f"MX {d}", [m.split(" ", 1)[1].rstrip(".").lower() for m in got] == [mx_host], ", ".join(got) or "missing")
    spf = [t for t in lookup(d, "TXT") if t.lower().startswith("v=spf1")]
    check(f"SPF {d}", spf == [f"v=spf1 include:_spf.{d} -all"], " | ".join(spf) or "missing")
    spf2 = [t for t in lookup("_spf." + d, "TXT") if t.lower().startswith("v=spf1")]
    check(f"SPF _spf.{d}", len(spf2) == 1 and f"ip4:{ip}" in spf2[0].split(), " | ".join(spf2) or "missing")
    dmarc = [t for t in lookup("_dmarc." + d, "TXT") if t.upper().startswith("V=DMARC1")]
    check(f"DMARC _dmarc.{d}", len(dmarc) == 1, " | ".join(dmarc) or "missing")
    tlsrpt = [t for t in lookup("_smtp._tls." + d, "TXT") if t.upper().startswith("V=TLSRPTV1")]
    check(f"TLS-RPT _smtp._tls.{d}", len(tlsrpt) == 1, " | ".join(tlsrpt) or "missing", required=False)
    sts = [t for t in lookup("_mta-sts." + d, "TXT") if t.upper().startswith("V=STSV1")]
    check(f"MTA-STS _mta-sts.{d}", len(sts) == 1, " | ".join(sts) or "missing (value from Admin -> Domains after deployment)", required=False)
    for name, want in [("_submissions._tcp." + d, f"465 smtp.{d}"), ("_imaps._tcp." + d, f"993 imap.{d}")]:
        got = lookup(name, "SRV")
        check(f"SRV {name}", any(g.rstrip(".").endswith(want) for g in got), ", ".join(got) or "missing", required=False)
    if a.dkim_selector:
        dkim = [t for t in lookup(f"{a.dkim_selector}._domainkey.{d}", "TXT") if "p=" in t]
        check(f"DKIM {a.dkim_selector}._domainkey.{d}", len(dkim) == 1 and len(dkim[0]) > 300,
              (f"{len(dkim[0])} characters" if dkim else "missing") + " (a 2048-bit key is ~400; shorter means the provider cut it)")
    else:
        check("DKIM", False, "pass --dkim-selector after deployment", required=False)

    ptr_name = ".".join(reversed(ip.split("."))) + ".in-addr.arpa"
    ptr = [p.rstrip(".").lower() for p in lookup(ptr_name, "PTR")]
    check(f"PTR {ip}", ptr == [mx_host], ", ".join(ptr) or "missing")

    print()
    for port, implicit, starttls, need in [(25, False, True, "220"), (465, True, False, "220"), (587, False, True, "220"), (993, True, False, "* OK")]:
        host = mx_host if port == 25 else ("imap." + d if port == 993 else "smtp." + d)
        ok, line = banner(host, ip, port, implicit, starttls)
        check(f"port {port} ({host})", ok and line.startswith(need), line)

    failed = sum(1 for ok, req in results if not ok and req)
    waiting = sum(1 for ok, req in results if not ok and not req)
    print(f"\n{len(results) - failed - waiting} ok, {failed} failed (required), {waiting} waiting (after deployment or optional)")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
