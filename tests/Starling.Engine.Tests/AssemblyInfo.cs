// SPDX-License-Identifier: Apache-2.0

// Bound the number of live page sessions while overlapping independent loads.
[assembly: Parallelize(Workers = 2, Scope = ExecutionScope.MethodLevel)]
