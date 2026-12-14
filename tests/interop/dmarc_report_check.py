"""Reads a DMARC aggregate report mail (RFC 7489 7.2) from stdin, as BlueMail's Outbound sends it, and checks it with
Python's own email and XML parsers: attachment named receiver!domain!begin!end.xml.gz, Appendix C structure, and a
record for doitac.test's Postfix (10.77.0.30) that passed DKIM and SPF alignment. Exit 0 and "OK" when it holds.

Usage: dmarc_report_check.py <policy-domain> <source-ip>  < message.eml
"""
import email
import email.policy
import gzip
import re
import sys
import xml.etree.ElementTree as ET


def main():
    domain, source = sys.argv[1], sys.argv[2]
    msg = email.message_from_bytes(sys.stdin.buffer.read(), policy=email.policy.default)
    subject = str(msg["Subject"])
    if not re.match(rf"Report Domain: {re.escape(domain)} Submitter: \S+ Report-ID: <[^>]+>$", subject):
        return f"subject: {subject}"
    parts = [p for p in msg.iter_attachments() if (p.get_filename() or "").endswith(".xml.gz")]
    if len(parts) != 1:
        return f"attachments: {[p.get_filename() for p in msg.iter_attachments()]}"
    name = parts[0].get_filename()
    if not re.match(rf"^[^!]+!{re.escape(domain)}!\d+!\d+\.xml\.gz$", name):
        return f"file name: {name}"
    root = ET.fromstring(gzip.decompress(parts[0].get_payload(decode=True)))
    if root.tag != "feedback":
        return f"root: {root.tag}"
    order = [e.tag for e in root]
    if order[:2] != ["report_metadata", "policy_published"] or set(order[2:]) != {"record"}:
        return f"elements: {order}"
    meta = root.find("report_metadata")
    begin, end = int(meta.findtext("date_range/begin")), int(meta.findtext("date_range/end"))
    if end - begin != 86399 or begin % 86400 != 0:
        return f"date range: {begin}..{end}"
    published = root.find("policy_published")
    if published.findtext("domain") != domain or published.findtext("p") != "reject" or published.findtext("adkim") != "s":
        return "policy_published: " + ET.tostring(published, encoding="unicode")
    for record in root.findall("record"):
        if (record.findtext("row/source_ip") == source and int(record.findtext("row/count")) >= 1
                and record.findtext("row/policy_evaluated/dkim") == "pass" and record.findtext("row/policy_evaluated/spf") == "pass"
                and record.findtext("identifiers/header_from") == domain
                and any(d.findtext("result") == "pass" and d.findtext("domain") == domain for d in record.findall("auth_results/dkim"))
                and record.findtext("auth_results/spf/result") == "pass"):
            return None
    return "no passing record for " + source + ": " + ET.tostring(root, encoding="unicode")[:2000]


if __name__ == "__main__":
    problem = main()
    print("OK" if problem is None else "FAIL " + problem)
    sys.exit(0 if problem is None else 1)
