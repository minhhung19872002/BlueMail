"""Occurrences of RRULEs by python-dateutil, the reference for BlueMail's own expansion (RecurrenceInteropTests).

stdin: lines "<DTSTART yyyymmddThhmmss>|<RRULE>"; stdout: per line the first 60 occurrences before 2040 as yyyymmddThhmm, comma-separated.
"""
import sys
from datetime import datetime
from dateutil.rrule import rrulestr

for line in sys.stdin.read().splitlines():
    start, rule = line.split("|", 1)
    dt = datetime.strptime(start, "%Y%m%dT%H%M%S")
    out = []
    for x in rrulestr(rule, dtstart=dt):
        if x.year >= 2040 or len(out) >= 60:
            break
        out.append(x.strftime("%Y%m%dT%H%M"))
    print(",".join(out))
