#pragma once
// Force-included before DuckDB/duckdb.cpp on MSVC.
// The fmt bundled in the amalgamation uses stdext::checked_array_iterator whenever
// _SECURE_SCL is defined. The MSVC STL always defines _SECURE_SCL, but removed that
// iterator in toolset v145. Undefining it once <yvals.h> has consumed it selects
// fmt's plain-pointer branch, which is what current fmt uses unconditionally.
#include <yvals.h>
#undef _SECURE_SCL
