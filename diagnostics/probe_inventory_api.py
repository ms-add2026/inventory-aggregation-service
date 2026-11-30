#!/usr/bin/env python3
"""Small, read-only diagnostic probe for PrologMobile paginated inventory API.

Only makes GET requests. Does not alter or repair the source response.
Uses Python standard library; deliberately bounded to avoid excessive traffic.
"""
import argparse
import collections
import concurrent.futures
import json
import getpass
import os
import math
import statistics
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

DEFAULT_URL = "https://stg.prologmobile.com/api/records"


def get_page(url, page, page_size, timeout, api_key):
    separator = "&" if "?" in url else "?"
    address = url + separator + urlencode({"page": page, "pageSize": page_size})
    started = time.monotonic()
    try:
        req = Request(address, headers={"Accept": "application/json", "User-Agent": "inventory-diagnostic/1.0", "X-API-Key": api_key})
        with urlopen(req, timeout=timeout) as resp:
            status = resp.status
            body = resp.read(2_000_000)  # defensive limit, larger than expected response
        value = json.loads(body)
        if not isinstance(value, dict):
            raise ValueError("Top-level response must be a JSON object")
        return {"page": page, "status": status, "milliseconds": round((time.monotonic() - started) * 1000, 1), "data": value}
    except (HTTPError, URLError, TimeoutError, ValueError, OSError) as ex:
        return {"page": page, "status": getattr(ex, "code", None), "milliseconds": round((time.monotonic() - started) * 1000, 1), "error": str(ex)}


def validate_run(responses, page_size):
    """Classify anomalies without mutating/normalizing returned pages."""
    issues = collections.Counter()
    examples = []
    boundary_ids = []
    seen = {}  # id -> (record, page, index)
    unique_per_page = {}
    last_record = None
    first = responses.get(1, {})
    if "error" in first:
        return {"classification": "invalid", "issues": {"request_error": 1}, "examples": [f"Page 1: {first['error']}"], "boundary_ids": [], "unique_ids": 0}
    reference = first.get("data", {})
    total_pages = reference.get("totalPages")
    total_records = reference.get("totalRecords")
    if (not isinstance(total_pages, int) or isinstance(total_pages, bool) or
        not isinstance(total_records, int) or isinstance(total_records, bool) or
        total_pages < 1 or total_records < 0 or
        total_pages != max(1, math.ceil(total_records / page_size))):
        issues["invalid_pagination_metadata"] += 1
        examples.append("Page 1 invalid totalPages/totalRecords metadata")
        return {"classification": "invalid", "issues": dict(issues), "examples": examples, "boundary_ids": [], "unique_ids": 0}

    for page in range(1, total_pages + 1):
        res = responses.get(page)
        if not res or "error" in res:
            issues["request_error"] += 1
            examples.append(f"Page {page}: {res.get('error', 'not returned') if res else 'not returned'}")
            last_record = None
            continue
        body = res["data"]
        records = body.get("records")
        if not isinstance(records, list):
            issues["invalid_records"] += 1
            examples.append(f"Page {page}: records is not an array")
            last_record = None
            continue
        if any(body.get(k) != v for k, v in (("page", page), ("pageSize", page_size),
                                               ("totalPages", total_pages), ("totalRecords", total_records))):
            issues["metadata_mismatch"] += 1
            examples.append(f"Page {page}: pagination metadata mismatch")

        expected = min(page_size, max(0, total_records - (page - 1) * page_size))
        previous_last = last_record
        overlap = False
        if page > 1 and records and isinstance(records[0], dict) and previous_last is not None and records[0].get("id") == previous_last.get("id"):
            if records[0] == previous_last:
                overlap = True
                boundary_ids.append(records[0]["id"])
            else:
                issues["conflicting_boundary_duplicate"] += 1
                examples.append(f"Page {page}: boundary ID {records[0].get('id')} has different fields")

        effective_count = len(records) - int(overlap)
        if effective_count != expected:
            issues["wrong_unique_page_count"] += 1
            examples.append(f"Page {page}: {len(records)} raw / {effective_count} after boundary overlap, expected {expected}")

        # Do not broadly deduplicate; only the exact first-record boundary match is tolerated.
        new_ids = set()
        for index, record in enumerate(records):
            if not isinstance(record, dict) or not isinstance(record.get("id"), int):
                issues["invalid_record"] += 1
                examples.append(f"Page {page}, position {index + 1}: invalid record/ID")
                continue
            rid = record["id"]
            if rid in seen:
                first_record, first_page, first_index = seen[rid]
                if overlap and index == 0 and first_page == page - 1 and first_index >= 0 and first_record == record:
                    # The one permitted duplicate was already recorded on preceding page.
                    continue
                category = "conflicting_duplicate" if record != first_record else "unexpected_duplicate"
                issues[category] += 1
                examples.append(f"Page {page}, position {index + 1}: ID {rid} repeats page {first_page}, position {first_index + 1}")
            else:
                seen[rid] = (record, page, index)
                new_ids.add(rid)
        unique_per_page[page] = len(new_ids)
        if len(new_ids) != expected:
            issues["wrong_new_ids_per_page"] += 1
            examples.append(f"Page {page}: {len(new_ids)} newly seen IDs; expected {expected}")
        last_record = records[-1] if records and isinstance(records[-1], dict) else None

    if len(seen) != total_records:
        issues["wrong_final_unique_count"] += 1
        examples.append(f"Unique IDs: {len(seen)}; metadata says {total_records}")

    classification = "invalid" if issues else "boundary_only" if boundary_ids else "clean"
    return {"classification": classification, "issues": dict(issues),
            "examples": examples[:15], "boundary_ids": boundary_ids,
            "unique_ids": len(seen), "expected_records": total_records,
            "total_pages": total_pages, "new_ids_per_page": unique_per_page}


def one_run(args, mode):
    first = get_page(args.url, 1, args.page_size, args.timeout, args.api_key)
    responses = {1: first}
    meta = first.get("data", {})
    total_pages = meta.get("totalPages")
    if "error" not in first and isinstance(total_pages, int) and not isinstance(total_pages, bool) and 1 < total_pages <= args.max_pages:
        nums = range(2, total_pages + 1)
        if mode == "concurrent":
            with concurrent.futures.ThreadPoolExecutor(max_workers=4) as executor:
                futures = {executor.submit(get_page, args.url, p, args.page_size, args.timeout, args.api_key): p for p in nums}
                for future in concurrent.futures.as_completed(futures):
                    res = future.result()
                    responses[res["page"]] = res
        else:
            for p in nums:
                responses[p] = get_page(args.url, p, args.page_size, args.timeout, args.api_key)
    elif "error" not in first and (not isinstance(total_pages, int) or total_pages > args.max_pages):
        first["error"] = f"Invalid totalPages or exceeds safety limit of {args.max_pages}"

    outcome = validate_run(responses, args.page_size)
    outcome["mode"] = mode
    outcome["requests"] = len(responses)
    outcome["request_statuses"] = [responses[p].get("status") for p in sorted(responses)]
    outcome["latency_ms_avg"] = round(statistics.mean(r["milliseconds"] for r in responses.values()), 1)
    return outcome


def main():
    parser = argparse.ArgumentParser(description="Bounded, read-only source inventory API probe")
    parser.add_argument("--url", default=DEFAULT_URL, help="API endpoint (without page parameters)")
    parser.add_argument("--runs", type=int, default=5, help="Number of runs PER mode (default: 5)")
    parser.add_argument("--page-size", type=int, default=25)
    parser.add_argument("--timeout", type=float, default=10)
    parser.add_argument("--delay", type=float, default=0.5, help="Delay between full runs, in seconds")
    parser.add_argument("--max-pages", type=int, default=20)
    parser.add_argument("--output", default="inventory_probe_results.json")
    args = parser.parse_args()
    if not (1 <= args.runs <= 20 and 1 <= args.page_size <= 100 and 0 <= args.delay and 1 <= args.max_pages <= 100):
        parser.error("Safety limits: runs 1..20 per mode, page-size 1..100, delay >= 0, max-pages 1..100")

    # Do not hardcode credentials or save them in diagnostic output.
    args.api_key = os.environ.get("INVENTORY_API_KEY") or getpass.getpass("Source API key (hidden): ").strip()
    if not args.api_key:
        parser.error("An API key is required (INVENTORY_API_KEY or secure prompt).")

    results = []
    for mode in ("sequential", "concurrent"):
        for n in range(args.runs):
            outcome = one_run(args, mode)
            results.append(outcome)
            print(f"{mode:10} run {n + 1:2}/{args.runs}: {outcome['classification']:13} "
                  f"unique={outcome['unique_ids']} boundary={outcome['boundary_ids']} issues={outcome['issues']}")
            if n + 1 < args.runs:
                time.sleep(args.delay)

    by_mode = {}
    for mode in ("sequential", "concurrent"):
        subset = [r for r in results if r["mode"] == mode]
        classification_counts = collections.Counter(r["classification"] for r in subset)
        issue_counts = collections.Counter()
        for r in subset:
            issue_counts.update(r["issues"])
        by_mode[mode] = {"run_classifications": dict(classification_counts),
                         "issue_occurrences": dict(issue_counts),
                         "runs_with_boundary_overlap": sum(bool(r["boundary_ids"]) for r in subset)}
    summary = {"url": args.url, "runs_per_mode": args.runs, "summary": by_mode, "runs": results}
    with open(args.output, "w", encoding="utf8") as fh:
        json.dump(summary, fh, indent=2)
    print("\nSUMMARY")
    print(json.dumps(by_mode, indent=2))
    print(f"\nSaved details to: {args.output}")


if __name__ == "__main__":
    main()
