             CMD        PROMPT('Start Source Entry Utility')
             PARM       KWD(SRCFILE) TYPE(*CHAR) LEN(21) PROMPT('Source file') CHOICE('Name, library/name')
             PARM       KWD(SRCMBR) TYPE(*NAME) LEN(10) MIN(1) PROMPT('Source member') CHOICE('Name')
             PARM       KWD(TYPE) TYPE(*CHAR) LEN(10) PROMPT('Source type') CHOICE('RPGLE, SQLRPGLE, DSPF, SQL ...')
