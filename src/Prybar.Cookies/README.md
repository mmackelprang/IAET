# Prybar.Cookies

Cookie capture, diffing, and analysis for Prybar investigations.

Cookie snapshots for `prybar cookies`. `FileCookieStore` keeps them in the project, `CookieDiffer` compares two of them, and
`CookieLifecycleAnalyzer` finds cookies that expire or change their value.

`CookieCollector` and `StorageScanner` read cookies and the storage of a page through a CDP session. No command uses them yet, so
no command makes a snapshot: `prybar cookies snapshot` lists those that are there.
