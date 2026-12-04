// faultyview: a view that throws in its startup, before it renders anything (Desktop-Plan.md DT3).
throw new InvalidOperationException("faultyview throws in its startup, on purpose");
