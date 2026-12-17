# Linked declarations and derived interfaces

[Task index](README.md) · RF-010, RF-060

Accepted locally on 2026-12-17. [Validation](validation.md)

Return direct child interfaces alongside directly implementing types. Include deeper interface descendants and implementations in transitive mode. Label the relationship so a derived interface is distinguishable from a class or struct. Group linked base and related declarations by logical declaration with physical source identity and project provenance. Keep unrelated namesakes separate. Count distinct entries consistently and preserve qualified lookup, generic arity, preview and overflow. Cover direct, transitive, diamond, linked and namesake cases. Own NavigationTools.FindImplementations, its listing/resolution helpers and navigation tests.
