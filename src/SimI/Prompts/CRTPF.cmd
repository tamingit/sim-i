             CMD        PROMPT('Create Physical File')
             PARM       KWD(FILE) TYPE(*CHAR) LEN(21) MIN(1) PROMPT('File') CHOICE('Name, library/name')
             PARM       KWD(SRCFILE) TYPE(*CHAR) LEN(21) DFT(QDDSSRC) PROMPT('Source file') CHOICE('Name, library/name')
             PARM       KWD(SRCMBR) TYPE(*CHAR) LEN(10) DFT(*FILE) PROMPT('Source member') CHOICE('Name')
