//! Type-only claim ordering compatible with .NET 10.0.14's comparison overload.
//!
//! Algorithm follows dotnet/runtime (MIT), ArraySortHelper<T>.Sort(Comparison<T>):
//! https://github.com/dotnet/runtime/blob/v10.0.14/src/libraries/System.Private.CoreLib/src/System/Collections/Generic/ArraySortHelper.cs
//! Copyright (c) .NET Foundation and Contributors. Equal-key swaps are observable
//! in antiforgery claim identities, so Rust's standard sorts are not substitutes.

use std::cmp::Ordering;

type Claim = (String, String);

fn compare(a: &Claim, b: &Claim) -> Ordering {
    a.0.encode_utf16().cmp(b.0.encode_utf16())
}

pub(crate) fn sort(claims: &mut [Claim]) {
    if claims.len() > 1 {
        let depth = 2 * (claims.len().ilog2() as usize + 1);
        intro_sort(claims, depth);
    }
}

fn swap_if_greater(values: &mut [Claim], a: usize, b: usize) {
    if compare(&values[a], &values[b]).is_gt() {
        values.swap(a, b);
    }
}

fn intro_sort(mut values: &mut [Claim], mut depth: usize) {
    while values.len() > 1 {
        let len = values.len();
        if len <= 16 {
            match len {
                2 => swap_if_greater(values, 0, 1),
                3 => {
                    swap_if_greater(values, 0, 1);
                    swap_if_greater(values, 0, 2);
                    swap_if_greater(values, 1, 2);
                }
                _ => insertion_sort(values),
            }
            return;
        }
        if depth == 0 {
            heap_sort(values);
            return;
        }
        depth -= 1;
        let pivot = partition(values);
        intro_sort(&mut values[pivot + 1..], depth);
        values = &mut values[..pivot];
    }
}

fn partition(values: &mut [Claim]) -> usize {
    let high = values.len() - 1;
    let middle = high / 2;
    swap_if_greater(values, 0, middle);
    swap_if_greater(values, 0, high);
    swap_if_greater(values, middle, high);
    let pivot = values[middle].clone();
    values.swap(middle, high - 1);
    let mut left = 0;
    let mut right = high - 1;
    while left < right {
        loop {
            left += 1;
            if !compare(&values[left], &pivot).is_lt() {
                break;
            }
        }
        loop {
            right -= 1;
            if !compare(&pivot, &values[right]).is_lt() {
                break;
            }
        }
        if left >= right {
            break;
        }
        values.swap(left, right);
    }
    if left != high - 1 {
        values.swap(left, high - 1);
    }
    left
}

fn insertion_sort(values: &mut [Claim]) {
    for next in 1..values.len() {
        let value = values[next].clone();
        let mut position = next;
        while position > 0 && compare(&value, &values[position - 1]).is_lt() {
            values[position] = values[position - 1].clone();
            position -= 1;
        }
        values[position] = value;
    }
}

fn heap_sort(values: &mut [Claim]) {
    let len = values.len();
    for index in (1..=len / 2).rev() {
        down_heap(values, index, len);
    }
    for size in (2..=len).rev() {
        values.swap(0, size - 1);
        down_heap(values, 1, size - 1);
    }
}

fn down_heap(values: &mut [Claim], mut index: usize, size: usize) {
    let value = values[index - 1].clone();
    while index <= size / 2 {
        let mut child = 2 * index;
        if child < size && compare(&values[child - 1], &values[child]).is_lt() {
            child += 1;
        }
        if !compare(&value, &values[child - 1]).is_lt() {
            break;
        }
        values[index - 1] = values[child - 1].clone();
        index = child;
    }
    values[index - 1] = value;
}

#[cfg(test)]
mod tests {
    use super::*;

    fn claim(kind: &str, value: &str) -> Claim {
        (kind.to_owned(), value.to_owned())
    }

    #[test]
    fn three_element_network_reverses_equal_keys_around_smaller_last_key() {
        let mut values = vec![
            claim("z", "first"),
            claim("z", "second"),
            claim("a", "small"),
        ];
        sort(&mut values);
        assert_eq!(
            values,
            vec![
                claim("a", "small"),
                claim("z", "second"),
                claim("z", "first")
            ]
        );
    }

    #[test]
    fn reference_http_tie_permutations_at_seventeen_and_thirty_three() {
        // Source-derived literal orders; the shared .NET HTTP gate independently
        // establishes acceptance/rejection of their compensated permutations.
        for (total, expected) in [
            (17, vec![4, 10, 9, 8, 7, 6, 5, 11, 12, 2, 1, 0, 3]),
            (
                33,
                vec![
                    12, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17, 16, 15, 14, 13, 27, 28, 10, 9, 8,
                    7, 6, 5, 4, 3, 2, 1, 0, 11,
                ],
            ),
        ] {
            let mut values = vec![
                claim("iss", "i"),
                claim("exp", "e"),
                claim("nbf", "n"),
                claim("z", "z"),
            ];
            values.extend((0..total - 4).map(|i| claim("custom", &format!("v{i}"))));
            sort(&mut values);
            let actual: Vec<_> = values
                .iter()
                .filter(|v| v.0 == "custom")
                .map(|v| v.1.as_str())
                .collect();
            let expected: Vec<_> = expected.into_iter().map(|i| format!("v{i}")).collect();
            assert_eq!(actual, expected);
        }
    }

    #[test]
    fn utf16_order_differs_from_unicode_scalar_order() {
        let mut values = vec![
            claim("z\u{e000}", "bmp"),
            claim("z\u{10000}", "supplementary"),
        ];
        sort(&mut values);
        assert_eq!(values[0].1, "supplementary");
    }

    #[test]
    fn heap_fallback_sorts_and_preserves_every_claim() {
        let mut values: Vec<_> = (0..97)
            .map(|i| claim(&format!("k{:02}", (i * 43) % 17), &format!("v{i}")))
            .collect();
        let mut original = values.clone();
        intro_sort(&mut values, 0);
        assert!(
            values
                .windows(2)
                .all(|pair| !compare(&pair[0], &pair[1]).is_gt())
        );
        values.sort();
        original.sort();
        assert_eq!(values, original);
    }
}
