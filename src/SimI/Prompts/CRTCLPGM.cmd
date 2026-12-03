             CMD        PROMPT('Create CL Program')
             PARM       KWD(PGM) TYPE(*CHAR) LEN(21) MIN(1) PROMPT('Program') CHOICE('Name, library/name')
             PARM       KWD(SRCFILE) TYPE(*CHAR) LEN(21) DFT(QCLSRC) PROMPT('Source file') CHOICE('Name, library/name')
             PARM       KWD(SRCMBR) TYPE(*CHAR) LEN(10) DFT(*PGM) PROMPT('Source member') CHOICE('Name')
