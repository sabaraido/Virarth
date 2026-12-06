/*
 * VIRSF's transient part: installing and unloading. From EtherDFS' etherdfs.c (http://etherdfs.sourceforge.net,
 * Copyright (C) 2017-2023 Mateusz Viste, MIT license: see LICENSE.TXT), changed for Virarth: no packet driver
 * and no server address (the host is behind the virarth-rpc device), the drive letter is the last free one
 * unless given, and at load the guest's code page goes to the host and the host's local time sets DOS' clock.
 *
 * Included at the end of virsf.c: everything here is in _TEXT and dropped when VIRSF goes resident.
 */

static struct sdastruct far *getsda(void) {
  /* DOS 3.0+ - GET ADDRESS OF SDA (Swappable Data Area)
   * AX = 5D06h
   *
   * CF set on error (AX=error code)
   * DS:SI -> sda pointer
   */
  unsigned short rds = 0, rsi = 0;
  _asm {
    mov ax, 5d06h
    push ds
    push si
    int 21h
    mov bx, ds
    mov cx, si
    pop si
    pop ds
    mov rds, bx
    mov rsi, cx
  }
  return(MK_FP(rds, rsi));
}

/* returns the CDS struct for drive. requires DOS 4+ */
static struct cdsstruct far *getcds(unsigned int drive) {
  /* static to preserve state: only do init once */
  static unsigned char far *dir;
  static int ok = -1;
  static unsigned char lastdrv;
  /* init of never inited yet */
  if (ok == -1) {
    /* DOS 3.x+ required - no CDS in earlier versions */
    ok = 1;
    /* offsets of CDS and lastdrv in the List of Lists depends on the DOS version:
     * DOS < 3   no CDS at all
     * DOS 3.0   lastdrv at 1Bh, CDS pointer at 17h
     * DOS 3.1+  lastdrv at 21h, CDS pointer at 16h */
    _asm {
      push si /* SI needs to be preserved */
      /* get the List of Lists into ES:BX */
      mov ah, 52h
      int 21h
      /* get the LASTDRIVE value */
      mov si, 21h /* 21h for DOS 3.1+, 1Bh on DOS 3.0 */
      mov ah, byte ptr es:[bx+si]
      mov lastdrv, ah
      /* get the CDS */
      mov si, 16h /* 16h for DOS 3.1+, 17h on DOS 3.0 */
      les bx, es:[bx+si]
      mov word ptr dir+2, es
      mov word ptr dir, bx
      /* restore the original SI value*/
      pop si
    }
    /* some OSes (at least OS/2) set the CDS pointer to FFFF:FFFF */
    if (dir == (unsigned char far *) -1l) ok = 0;
  } /* end of static initialization */
  if (ok == 0) return(NULL);
  if (drive >= lastdrv) return(NULL);   /* lastdrv is a count of drives (LASTDRIVE=Z: 26) */
  /* return the CDS array entry for drive - note that currdir_size depends on
   * DOS version: 0x51 on DOS 3.x, and 0x58 on DOS 4+ */
  return((struct cdsstruct __far *)((unsigned char __far *)dir + (drive * 0x58 /*currdir_size*/)));
}

/* primitive message output used instead of printf() to limit memory usage
 * and binary size */
static void outmsg(char *s) {
  _asm {
    mov ah, 9h  /* DOS 1+ - WRITE STRING TO STANDARD OUTPUT */
    mov dx, s   /* small memory model: no need to set DS, 's' is an offset */
    int 21h
  }
}

/* zero out an object of l bytes */
static void zerobytes(void *obj, unsigned short l) {
  unsigned char *o = obj;
  while (l-- != 0) {
    *o = 0;
    o++;
  }
}

#define ARGFL_QUIET 1
#define ARGFL_UNLOAD 4

/* a structure used to pass and decode arguments between main() and parseargv() */
struct argstruct {
  int argc;    /* original argc */
  char **argv; /* original argv */
  unsigned char flags; /* ARGFL_QUIET, ARGFL_UNLOAD */
  unsigned char drive; /* the drive to map (2 = C:, ...), or 0xff for the last free one */
};

/* parses "VIRSF [X:] [/Q]" and "VIRSF /U [/Q]". returns 0 on success, non-zero otherwise */
static int parseargv(struct argstruct *args) {
  int i;
  args->drive = 0xff;
  for (i = 1; i < args->argc; i++) {
    char *a = args->argv[i];
    if ((a[0] != 0) && (a[1] == ':') && (a[2] == 0)) {
      unsigned char d = DRIVETONUM(a[0]);
      if ((d < 2) || (d > 25) || (args->drive != 0xff)) return(-2);
      args->drive = d;
      continue;
    }
    if ((a[0] == '/') && (a[1] != 0) && (a[2] == 0)) {
      switch (a[1] | 0x20) {
        case 'q': args->flags |= ARGFL_QUIET; break;
        case 'u': args->flags |= ARGFL_UNLOAD; break;
        default: return(-5);
      }
      continue;
    }
    return(-1);
  }
  if ((args->flags & ARGFL_UNLOAD) && (args->drive != 0xff)) return(-1);
  return(0);
}

/* allocates sz bytes of memory and returns the segment to allocated memory or
 * 0 on error. the allocation strategy is 'highest possible' (last fit) to
 * avoid memory fragmentation */
static unsigned short allocseg(unsigned short sz) {
  unsigned short volatile res = 0;
  /* sz should contains number of 16-byte paragraphs instead of bytes */
  sz += 15; /* make sure to allocate enough paragraphs */
  sz >>= 4;
  /* ask DOS for memory */
  _asm {
    push cx /* save cx */
    /* set strategy to 'last fit' */
    mov ax, 5800h /* al = 0 means 'get strategy' */
    int 21h       /* now current strategy is in ax */
    mov cx, ax    /* copy current strategy to cx */
    mov ax, 5801h /* al = 1 means 'set strategy' */
    mov bx, 2     /* 2 = 'last fit' (bh MUST be 0 otherw. fails on DOS 6.22) */
    int 21h
    /* do the allocation now */
    mov ah, 48h     /* alloc memory (DOS 2+) */
    mov bx, sz      /* number of paragraphs to allocate */
    int 21h         /* returns allocated segment in AX */
    /* check CF */
    jc failed
    mov res, ax     /* set res to actual result */
    failed:
    /* set strategy back to its initial setting */
    mov ax, 5801h
    mov bx, cx
    int 21h
    pop cx    /* restore cx */
  }
  return(res);
}

/* free segment previously allocated through allocseg() */
static void freeseg(unsigned short segm) {
  _asm {
    mov ah, 49h   /* free memory (DOS 2+) */
    mov es, segm  /* put segment to free into ES */
    int 21h
  }
}

/* the "MVet" signature near the start of VIRSF's INT 2Fh handler (EtherDFS used a fixed offset, which moves
 * whenever the handler's prologue does), or NULL */
static unsigned char far *findsig(unsigned char far *p) {
  int i;
  for (i = 0; i < 64; i++, p++) {
    if ((p[0] == 'M') && (p[1] == 'V') && (p[2] == 'e') && (p[3] == 't')) return(p);
  }
  return(NULL);
}

/* patch the TSR routine so it uses my new DS. return 0 on success, non-zero otherwise. */
static int updatetsrds(void) {
  unsigned short newds;
  unsigned char far *ptr;
  newds = 0;
  _asm {
    push ds
    pop newds
  }
  ptr = findsig((unsigned char far *)inthandler);
  if (ptr == NULL) return(-1);
  /* the signature is followed by "push ax" and "mov ax, imm16": the imm16 is at offset 6 */
  ((unsigned short far *)ptr)[3] = newds;
  ptr = findsig((unsigned char far *)int28handler);
  if (ptr == NULL) return(-1);
  ((unsigned short far *)ptr)[3] = newds;
  return(0);
}

/* scans the 2Fh interrupt for some available 'multiplex id' in the range
 * C0..FF. also checks for VIRSF presence at the same time. returns:
 *  - the available id if found
 *  - the id of the already-present VIRSF instance
 *  - 0 if no available id found
 * presentflag set to 0 if no VIRSF found loaded, non-zero otherwise. */
static unsigned char findfreemultiplex(unsigned char *presentflag) {
  unsigned char id = 0, freeid = 0, pflag = 0;
  _asm {
    mov id, 0C0h /* start scanning at C0h */
    checkid:
    xor al, al   /* subfunction is 'installation check' (00h) */
    mov ah, id
    int 2Fh
    /* is it free? (AL == 0) */
    test al, al
    jnz notfree    /* not free - is it me perhaps? */
    mov freeid, ah /* it's free - remember it, I may use it myself soon */
    jmp checknextid
    notfree:
    /* is it me? (AL=FF + BX=5652 CX=7EA ["VR" 2026]) */
    cmp al, 0ffh
    jne checknextid
    cmp bx, 5652h
    jne checknextid
    cmp cx, 7eah
    jne checknextid
    /* if here, then it's me... */
    mov ah, id
    mov freeid, ah
    mov pflag, 1
    jmp gameover
    checknextid:
    /* if not me, then check next id */
    inc id
    jnz checkid /* if id is zero, then all range has been covered (C0..FF) */
    gameover:
  }
  *presentflag = pflag;
  return(freeid);
}

int main(int argc, char **argv) {
  struct argstruct args;
  struct cdsstruct far *cds;
  unsigned char tmpflag = 0, drverr, shared = 1;
  int i;
  unsigned short volatile newdataseg; /* 'volatile' just in case the compiler would try to optimize it out, since I set it through in-line assembly */

  /* set all drive mappings as 'unused' */
  for (i = 0; i < 26; i++) glob_data.ldrv[i] = 0xff;

  /* parse command-line arguments */
  zerobytes(&args, sizeof(args));
  args.argc = argc;
  args.argv = argv;
  if (parseargv(&args) != 0) {
    #include "msg\\help.c"
    return(1);
  }

  /* check DOS version - I require DOS 5.0+ */
  _asm {
    mov ax, 3306h
    int 21h
    mov tmpflag, bl
    inc al /* if AL was 0xFF ("unsupported function"), it is 0 now */
    jnz done
    mov tmpflag, 0 /* if AL is 0 (hence was 0xFF), set dosver to 0 */
    done:
  }
  if (tmpflag < 5) { /* tmpflag contains DOS version or 0 for 'unknown' */
    #include "msg\\unsupdos.c"
    return(1);
  }

  /* look whether or not it's ok to install a network redirector at int 2F */
  _asm {
    mov tmpflag, 0
    mov ax, 1100h
    int 2Fh
    dec ax /* if AX was set to 1 (ie. "not ok to install"), it's zero now */
    jnz goodtogo
    mov tmpflag, 1
    goodtogo:
  }
  if (tmpflag != 0) {
    #include "msg\\noredir.c"
    return(1);
  }

  /* is it all about unloading myself? */
  if ((args.flags & ARGFL_UNLOAD) != 0) {
    unsigned char virsfid;
    unsigned short myseg, myoff, mydataseg;
    struct tsrshareddata far *tsrdata;

    /* am I loaded at all? */
    virsfid = findfreemultiplex(&tmpflag);
    if (tmpflag == 0) { /* not loaded, cannot unload */
      #include "msg\\notload.c"
      return(1);
    }
    /* am I still at the top of the int 2Fh chain? */
    _asm {
      push ax
      push bx
      push es
      mov ax, 352Fh  /* AH=35h 'GetVect' for int 2Fh */
      int 21h
      mov myseg, es
      mov myoff, bx
      pop es
      pop bx
      pop ax
    }
    if (findsig((unsigned char far *)MK_FP(myseg, myoff)) == NULL) {
      #include "msg\\othertsr.c"
      return(1);
    }
    /* get the ptr to TSR's data */
    _asm {
      push ax
      push bx
      push cx
      pushf
      mov ah, virsfid
      mov al, 1
      mov cx, 5652h
      mov myseg, 0ffffh
      int 2Fh /* AX should be 0, and BX:CX contains the address */
      test ax, ax
      jnz fail
      mov myseg, bx
      mov myoff, cx
      fail:
      popf
      pop cx
      pop bx
      pop ax
    }
    if (myseg == 0xffffu) {
      #include "msg\\tsrcomfa.c"
      return(1);
    }
    tsrdata = MK_FP(myseg, myoff);
    mydataseg = myseg;
    /* INT 28h: mine must still be on top too (a VIRSF from before the shutdown support didn't hook it) */
    if (tsrdata->prev_28_handler_seg != 0) {
      unsigned short seg28, off28;
      _asm {
        push bx
        push es
        mov ax, 3528h
        int 21h
        mov seg28, es
        mov off28, bx
        pop es
        pop bx
      }
      if (findsig((unsigned char far *)MK_FP(seg28, off28)) == NULL) {
        #include "msg\\othertsr.c"
        return(1);
      }
      seg28 = tsrdata->prev_28_handler_seg;
      off28 = tsrdata->prev_28_handler_off;
      _asm {
        push ds
        push dx
        mov dx, off28
        mov ax, seg28
        mov ds, ax
        mov ax, 2528h
        int 21h
        pop dx
        pop ds
      }
    }
    /* restore previous int 2f handler (under DS:DX, AH=25h, INT 21h)*/
    myseg = tsrdata->prev_2f_handler_seg;
    myoff = tsrdata->prev_2f_handler_off;
    _asm {
      push ax
      push ds
      push dx
      mov ax, myseg
      push ax
      pop ds
      mov dx, myoff
      mov ax, 252Fh
      int 21h
      pop dx
      pop ds
      pop ax
    }
    /* set all mapped drives as 'not available' */
    for (i = 0; i < 26; i++) {
      if (tsrdata->ldrv[i] == 0xff) continue;
      cds = getcds(i);
      if (cds != NULL) cds->flags = 0;
    }
    /* free TSR's data/stack seg and its PSP */
    freeseg(mydataseg);
    freeseg(tsrdata->pspseg);
    if ((args.flags & ARGFL_QUIET) == 0) {
      #include "msg\\unloaded.c"
    }
    return(0);
  }

  /* is virarth-rpc there? (a port with nothing behind it reads FFh) */
  _asm {
    push dx
    mov dx, RPC_STAT
    in al, dx
    mov tmpflag, al
    pop dx
  }
  if (tmpflag == 0xff) {
    /* /Q (as AUTOEXEC.BAT runs it): a VM that shares no folder is no error */
    if ((args.flags & ARGFL_QUIET) == 0) {
      #include "msg\\nodev.c"
    }
    return(1);
  }

  /* remember current int 2f handler, we might over-write it soon (also I
   * use it to see if I'm already loaded) */
  _asm {
    mov ax, 352fh; /* AH=GetVect AL=2F */
    push es /* save ES and BX (will be overwritten) */
    push bx
    int 21h
    mov word ptr [glob_data + GLOB_DATOFF_PREV2FHANDLERSEG], es
    mov word ptr [glob_data + GLOB_DATOFF_PREV2FHANDLEROFF], bx
    pop bx
    pop es
  }

  /* is the TSR installed already? */
  glob_multiplexid = findfreemultiplex(&tmpflag);
  if (tmpflag != 0) { /* already loaded */
    #include "msg\\alrload.c"
    return(1);
  } else if (glob_multiplexid == 0) { /* no free multiplex id found */
    #include "msg\\nomultpx.c"
    return(1);
  }

  /* the drive letter: the one asked for, else the last free one (D: or higher). Without one, VIRSF can still
   * set the clock and shut down: the host says after HELLO whether it shares a folder at all. */
  drverr = 0;
  if (args.drive == 0xff) {
    for (i = 25; i >= 3; i--) {
      cds = getcds(i);
      if ((cds != NULL) && (cds->flags == 0)) break;
    }
    if (i < 3) drverr = 1;
    else args.drive = i;
  } else {
    cds = getcds(args.drive);
    if (cds == NULL) drverr = 1;
    else if (cds->flags != 0) drverr = 2;
  }
  if (drverr == 0) glob_data.ldrv[args.drive] = 2; /* the host has one shared folder: it ignores the drive ("C:") */
  else args.drive = 0;

  /* allocate a new segment for all my internal needs, and use it right away
   * as DS */
  newdataseg = allocseg(DATASEGSZ);
  if (newdataseg == 0) {
    #include "msg\\memfail.c"
    return(1);
  }

  /* copy current DS into the new segment and switch to new DS/SS */
  _asm {
    /* save registers on the stack */
    push es
    push cx
    push si
    push di
    pushf
    /* copy the memory block */
    mov cx, DATASEGSZ  /* copy cx bytes */
    xor si, si         /* si = 0*/
    xor di, di         /* di = 0 */
    cld                /* clear direction flag (increment si/di) */
    mov es, newdataseg /* load es with newdataseg */
    rep movsb          /* execute copy DS:SI -> ES:DI */
    /* restore registers (but NOT es, instead save it into AX for now) */
    popf
    pop di
    pop si
    pop cx
    pop ax
    /* switch to the new DS _AND_ SS now */
    push es
    push es
    pop ds
    pop ss
    /* restore ES */
    push ax
    pop es
  }

  /* patch the TSR so it uses my new DS */
  if (updatetsrds() != 0) {
    #include "msg\\relfail.c"
    freeseg(newdataseg);
    return(1);
  }

  /* remember the SDA address (will be useful later) */
  glob_sdaptr = getsda();

  /* hello to the host: my code page (so it can name files in it), its local time back (DOS' clock) */
  {
    unsigned short *ax;
    unsigned char *answer;
    unsigned short cp = 437, year, len;
    unsigned char mon, day, hour, min, sec;
    _asm {
      mov ax, 6601h   /* DOS 3.3+ - GET GLOBAL CODE PAGE TABLE: BX = active code page */
      int 21h
      jc nocp
      mov cp, bx
      nocp:
    }
    ((unsigned short *)(glob_pktdrv_sndbuff + 60))[0] = cp;
    glob_pktdrv_sndbuff[62] = 'V';  /* "V2": this VIRSF knows the flags (an older host takes the code page only) */
    glob_pktdrv_sndbuff[63] = '2';
    len = sendquery(AL_HELLO, args.drive, 4, &answer, &ax);
    if ((len != 7) && (len != 8)) {
      #include "msg\\nohost.c"
      freeseg(newdataseg);
      return(1);
    }
    if (len == 8) shared = answer[7] & 1;   /* an older host only ran virarth-rpc for a shared folder */
    year = ((unsigned short *)answer)[0];
    mon = answer[2]; day = answer[3]; hour = answer[4]; min = answer[5]; sec = answer[6];
    _asm {
      mov ah, 2Bh     /* set date: CX year, DH month, DL day */
      mov cx, year
      mov dh, mon
      mov dl, day
      int 21h
      mov ah, 2Dh     /* set time: CH hour, CL minute, DH second, DL 1/100 */
      mov ch, hour
      mov cl, min
      mov dh, sec
      mov dl, 0
      int 21h
    }
  }

  if (shared && (drverr != 0)) {
    if (drverr == 1) {
      #include "msg\\mapfail.c"
    } else {
      #include "msg\\drvactiv.c"
    }
    freeseg(newdataseg);
    return(1);
  }

  if (!shared) {
    /* no drive; VIRSF stays for the shutdown */
    glob_data.ldrv[args.drive] = 0xff;
    if ((args.flags & ARGFL_QUIET) == 0) {
      #include "msg\\noshare.c"
    }
  } else {
  /* set the drive as a 'network' drive (also add the PHYSICAL bit, otherwise MS-DOS 6.0 will ignore it) */
  cds = getcds(args.drive);
  cds->flags = CDSFLAG_NET | CDSFLAG_PHY;
  /* set 'current path' to root, to avoid inheriting any garbage */
  cds->current_path[0] = 'A' + args.drive;
  cds->current_path[1] = ':';
  cds->current_path[2] = '\\';
  cds->current_path[3] = 0;
  }

  if (shared && ((args.flags & ARGFL_QUIET) == 0)) {
    char buff[6];
    #include "msg\\instlled.c"
    buff[0] = 'A' + args.drive;
    buff[1] = ':';
    buff[2] = '\r';
    buff[3] = '\n';
    buff[4] = '$';
    outmsg(buff);
  }

  /* get the segment of the PSP (might come handy later) */
  _asm {
    mov ah, 62h          /* get current PSP address */
    int 21h              /* returns the segment of PSP in BX */
    mov word ptr [glob_data + GLOB_DATOFF_PSPSEG], bx  /* copy PSP segment to glob_pspseg */
  }

  /* free the environment (env segment is at offset 2C of the PSP) */
  _asm {
    mov es, word ptr [glob_data + GLOB_DATOFF_PSPSEG] /* load ES with PSP's segment */
    mov es, es:[2Ch]    /* get segment of the env block */
    mov ah, 49h         /* free memory (DOS 2+) */
    int 21h
  }

  /* set up the TSR (INT 2F catching) */
  _asm {
    cli
    mov ax, 252fh /* AH=set interrupt vector  AL=2F */
    push ds /* preserve DS and DX */
    push dx
    push cs /* set DS to current CS, that is provide the */
    pop ds  /* int handler's segment */
    mov dx, offset inthandler /* int handler's offset */
    int 21h
    pop dx /* restore DS and DX to previous values */
    pop ds
    sti
  }

  /* and INT 28h (DOS idle), which asks the host whether to shut down */
  {
    unsigned short seg28, off28;
    _asm {
      push es
      push bx
      mov ax, 3528h
      int 21h
      mov seg28, es
      mov off28, bx
      pop bx
      pop es
    }
    glob_data.prev_28_handler_seg = seg28;
    glob_data.prev_28_handler_off = off28;
  }
  _asm {
    cli
    mov ax, 2528h
    push ds
    push dx
    push cs
    pop ds
    mov dx, offset int28handler
    int 21h
    pop dx
    pop ds
    sti
  }

  /* Turn self into a TSR and free memory I won't need any more: keep the PSP and BEGTEXT (the resident
   * code) only, (sizeof(BEGTEXT) + sizeof(PSP) + 15) / 16 paragraphs. The data lives in newdataseg. */
  _asm {
    mov ax, 3100h  /* AH=31 'terminate+stay resident', AL=0 exit code */
    mov dx, offset begtextend /* DX = offset of resident code end     */
    add dx, 256    /* add size of PSP (256 bytes)                     */
    add dx, 15     /* add 15 to avoid truncating last paragraph       */
    shr dx, 4      /* bytes to paragraphs (286+, like the rest of VIRSF) */
    int 21h
  }

  return(0); /* never reached, but compiler complains if not present */
}
