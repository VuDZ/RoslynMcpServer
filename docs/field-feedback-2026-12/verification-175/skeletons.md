# Readable skeletons and directory pages

[Task index](README.md) · Skeleton feedback

Accepted locally on 2026-12-17. [Validation](validation.md)

Keep region directive lines separate from the following member in get_class_skeleton. Preserve get_code_skeleton single-file behavior. Let clients continue past 20 files using a stable bounded page and explicit next offset, keeping existing inclusion rules and default size. Cover nested regions, an end directive, more than 20 files, ordering, invalid offsets and directory filters. Own skeleton generation, the get_code_skeleton handler and relevant tests.
