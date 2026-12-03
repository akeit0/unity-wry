use std::borrow::Cow;
use std::io::{self, Read, Seek, SeekFrom, Write};
use std::ops::Range;

use wry::http::{StatusCode, header, response::Builder};

use super::{AssetResponse, MAX_READ_BYTES};

// Bound the seeks and MIME framing a single request can demand.
const MAX_RANGES: usize = 16;
// Media elements open with `bytes=0-`. Reader threads buffer only one bounded
// span per open-ended range. Clients can request the next span using Content-Range.
pub(super) const MAX_OPEN_RANGE: u64 = 8 * 1024 * 1024;

/// None means ignore a malformed/unknown Range header. An empty selection means 416.
pub(super) fn parse(value: &str, len: u64) -> Option<Vec<Range<u64>>> {
    let (unit, specs) = value.trim().split_once('=')?;
    if !unit.eq_ignore_ascii_case("bytes") {
        return None;
    }
    let mut parts: Vec<Range<u64>> = Vec::new();
    let mut has_explicit_start = false;
    let mut specs = specs
        .split(',')
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .peekable();
    specs.peek()?;
    for (i, spec) in specs.enumerate() {
        if i == MAX_RANGES {
            return Some(Vec::new());
        }
        let (first, last) = spec.split_once('-')?;
        let mut range = if first.is_empty() {
            len.saturating_sub(decimal(last)?)..len
        } else {
            let start = decimal(first)?;
            let end = if last.is_empty() {
                start.saturating_add(MAX_OPEN_RANGE - 1)
            } else {
                decimal(last)?
            };
            if end < start {
                return None;
            }
            start..end.saturating_add(1).min(len)
        };
        if range.is_empty() {
            continue;
        }
        has_explicit_start |= !first.is_empty();

        // Keep the order requested, putting a merged span at its first occurrence.
        let mut position = parts.len();
        for index in (0..parts.len()).rev() {
            let other = &parts[index];
            if range.start <= other.end && other.start <= range.end {
                range = range.start.min(other.start)..range.end.max(other.end);
                parts.remove(index);
                position = index;
            }
        }
        parts.insert(position, range);
    }
    // Apply the read limit after clipping to EOF and merging overlaps.
    if parts.iter().map(|part| part.end - part.start).sum::<u64>() > MAX_READ_BYTES {
        if let [part] = parts.as_mut_slice() {
            if has_explicit_start {
                part.end = part.start + MAX_READ_BYTES;
            } else {
                // Suffix requests still get the end of the file.
                part.start = part.end - MAX_READ_BYTES;
            }
        } else {
            parts.clear();
        }
    }
    Some(parts)
}

fn decimal(s: &str) -> Option<u64> {
    if s.is_empty() || !s.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    // HTTP positions have no digit limit. Anything larger than u64 is beyond EOF.
    Some(s.parse().unwrap_or(u64::MAX))
}

pub(super) fn response(
    file: &mut (impl Read + Seek),
    parts: &[Range<u64>],
    len: u64,
    mime: &str,
    builder: Builder,
) -> io::Result<AssetResponse> {
    let mut builder = builder.status(StatusCode::PARTIAL_CONTENT);
    let mut body = Vec::new();
    let content_range = |r: &Range<u64>| format!("bytes {}-{}/{len}", r.start, r.end - 1);
    let data_len: u64 = parts.iter().map(|r| r.end - r.start).sum(); // disjoint subsets of one file
    let data_len = usize::try_from(data_len).map_err(io::Error::other)?;
    if let [part] = parts {
        builder = builder
            .header(header::CONTENT_TYPE, mime)
            .header(header::CONTENT_RANGE, content_range(part));
        body.try_reserve_exact(data_len).map_err(io::Error::other)?;
        append_range(file, part, &mut body)?;
    } else {
        let boundary = uuid::Uuid::new_v4().simple().to_string();
        // Includes room for three 20-digit positions, the headers and the closing delimiter.
        let framing = parts.len() * (boundary.len() + mime.len() + 128) + boundary.len() + 6;
        let capacity = data_len
            .checked_add(framing)
            .ok_or(io::ErrorKind::OutOfMemory)?;
        body.try_reserve_exact(capacity).map_err(io::Error::other)?;
        builder = builder.header(
            header::CONTENT_TYPE,
            format!("multipart/byteranges; boundary={boundary}"),
        );
        for part in parts {
            write!(
                body,
                "--{boundary}\r\nContent-Type: {mime}\r\nContent-Range: {}\r\n\r\n",
                content_range(part)
            )?;
            append_range(file, part, &mut body)?;
            body.extend_from_slice(b"\r\n");
        }
        write!(body, "--{boundary}--\r\n")?;
    }
    Ok(builder
        .header(header::CONTENT_LENGTH, body.len())
        .body(Cow::Owned(body))
        .unwrap())
}

fn append_range(
    file: &mut (impl Read + Seek),
    part: &Range<u64>,
    body: &mut Vec<u8>,
) -> io::Result<()> {
    file.seek(SeekFrom::Start(part.start))?;
    let offset = body.len();
    body.resize(offset + (part.end - part.start) as usize, 0);
    file.read_exact(&mut body[offset..])
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;
    use wry::http::Response;

    #[test]
    fn normalizes_ranges_and_retains_request_order() {
        assert_eq!(
            parse("Bytes=90-, 0-9, 1000-, -15", 100).unwrap(),
            [85..100, 0..10]
        );
        for value in [
            "bytes=7-8,0-2,3-6,8-500",
            "bytes=-99999999999999999999999999",
        ] {
            let parts = parse(value, 100).unwrap();
            assert_eq!(parts.len(), 1);
            assert_eq!(parts[0], 0..100);
        }
        for (value, len) in [("bytes=100-", 100), ("bytes=-0", 6), ("bytes=0-", 0)] {
            assert!(parse(value, len).unwrap().is_empty());
        }
        for value in [
            "items=1-2",
            "bytes=,",
            "bytes=1-0",
            "bytes=+1-2",
            "bytes=0-1,x-y",
        ] {
            assert!(parse(value, 100).is_none());
        }
        let large = 4 * MAX_OPEN_RANGE;
        let only = |value: &str| {
            let parts = parse(value, large).unwrap();
            assert_eq!(parts.len(), 1, "{value}");
            parts[0].clone()
        };
        assert_eq!(only("bytes=0-"), 0..MAX_OPEN_RANGE);
        assert_eq!(only("bytes=10-"), 10..10 + MAX_OPEN_RANGE);
        assert_eq!(only(&format!("bytes={}-", large - 3)), large - 3..large);
        // A closed range names its length explicitly.
        assert_eq!(only(&format!("bytes=0-{}", large - 1)), 0..large);
        let limit = ["0-1"; MAX_RANGES].join(",");
        assert_eq!(parse(&format!("bytes={limit}"), 10), parse("bytes=0-1", 10));
        assert!(parse(&format!("bytes={limit},0-1"), 10).unwrap().is_empty());
    }

    #[test]
    fn caps_the_total_bytes_after_merging_ranges() {
        let limit = MAX_READ_BYTES;
        let file_len = 2 * limit;
        let half = limit / 2;
        for (value, expected) in [
            (format!("bytes=0-{}", file_len - 1), 0..limit),
            (format!("bytes=1-{}", file_len - 1), 1..limit + 1),
            (format!("bytes=-{}", limit + 1), file_len - limit..file_len),
            (
                format!("bytes=0-{},{}-{}", limit - 1, half, file_len - 1),
                0..limit,
            ),
        ] {
            let parts = parse(&value, file_len).unwrap();
            assert_eq!(parts.len(), 1, "{value}");
            assert_eq!(parts[0], expected, "{value}");
        }

        let oversized = format!("bytes=0-{},{}-{}", half - 1, half + 1, limit + 1);
        assert!(parse(&oversized, file_len).unwrap().is_empty());
        let disjoint = format!("bytes=0-{},{}-{limit}", half - 1, half + 1);
        assert_eq!(
            parse(&disjoint, file_len).unwrap(),
            [0..half, half + 1..limit + 1]
        );
    }

    #[test]
    fn encodes_binary_parts_and_rejects_a_short_read() {
        let data = [0, 255, 1, 2, 3, 128, 13, 10];
        let parts = [5..8, 0..2];
        let reply = response(
            &mut Cursor::new(data),
            &parts,
            8,
            "image/png",
            Response::builder(),
        )
        .unwrap();
        assert_eq!(reply.status(), StatusCode::PARTIAL_CONTENT);
        assert!(!reply.headers().contains_key(header::CONTENT_RANGE));
        let boundary = reply.headers()[header::CONTENT_TYPE]
            .to_str()
            .unwrap()
            .strip_prefix("multipart/byteranges; boundary=")
            .unwrap();
        let mut expected = Vec::new();
        for (range, payload) in [("5-7", &data[5..8]), ("0-1", &data[..2])] {
            write!(
                expected,
                "--{boundary}\r\nContent-Type: image/png\r\nContent-Range: bytes {range}/8\r\n\r\n"
            )
            .unwrap();
            expected.extend_from_slice(payload);
            expected.extend_from_slice(b"\r\n");
        }
        write!(expected, "--{boundary}--\r\n").unwrap();
        assert_eq!(
            reply.headers()[header::CONTENT_LENGTH],
            expected.len().to_string()
        );
        assert_eq!(reply.body().as_ref(), expected);
        assert_eq!(
            response(
                &mut Cursor::new(&data[..6]),
                &parts,
                8,
                "image/png",
                Response::builder()
            )
            .unwrap_err()
            .kind(),
            io::ErrorKind::UnexpectedEof
        );
    }
}
