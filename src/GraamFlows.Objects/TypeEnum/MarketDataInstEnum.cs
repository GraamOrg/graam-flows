namespace GraamFlows.Objects.TypeEnum;

public enum MarketDataInstEnum
{
    None,
    Libor1M,
    Libor3M,
    Libor6M,
    Libor12M,
    Swap2Y,
    Swap3Y,
    Swap4Y,
    Swap5Y,
    Swap6Y,
    Swap7Y,
    Swap8Y,
    Swap9Y,
    Swap10Y,
    Swap12Y,
    Swap15Y,
    Swap20Y,
    Swap25Y,
    Swap30Y,
    Sofr30Avg,
    Sofr90Avg,
    Sofr180Avg,
    SofrIndex,

    // Forward-looking Term SOFR rates of a stated tenor (graam-flows#178). A term rate is set in
    // advance for its tenor; the SOFR averages above are compounded in arrears. They are
    // different rates, so a Term SOFR floater has its own member rather than riding an average.
    // Appended, so every existing member keeps its ordinal.
    TermSofr1M,
    TermSofr3M,
    TermSofr6M,

    // The one-year rates an adjustable-rate mortgage certificate resets on (#6690). One-Year CMT is
    // the one-year Treasury constant-maturity yield; 12-month CME Term SOFR is the forward-looking term
    // rate of that tenor. Each is its own index, never a proxy of another. A document's "Adjusted" CME
    // Term SOFR adds a spread adjustment its own definition states; the engine carries only the index.
    // Appended, so every existing member keeps its ordinal.
    Cmt1Y,
    TermSofr12M,

    // The other indexes a hybrid adjustable-rate mortgage certificate resets on (graam-flows#247), each
    // its own rate. CmtNY / Cmt6M are Treasury constant-maturity yields. TBill6M is the six-month
    // Treasury bill auction average, on an investment basis. Mta12M is the 12-month average of the
    // one-year CMT. Cofi11 is the 11th District Cost of Funds.
    // Appended, so every existing member keeps its ordinal.
    Cmt6M,
    Cmt3Y,
    Cmt5Y,
    TBill6M,
    Mta12M,
    Cofi11,

    // Three more a hybrid adjustable-rate mortgage certificate or a class resets on (graam-flows#275),
    // each its own rate. Cmt10Y is the ten-year Treasury constant-maturity yield. Pmms30Y is the primary
    // mortgage market rate, 30-year fixed. FedCofi is the Federal Cost of Funds, not the 11th District's.
    // Appended, so every existing member keeps its ordinal.
    Cmt10Y,
    Pmms30Y,
    FedCofi
}

public enum MarketDataTypeEnum
{
    Swap,
    Deposit
}