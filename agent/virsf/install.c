/*
 * VIRSF's transient part: installing and unloading. From EtherDFS' etherdfs.c (http://etherdfs.sourceforge.net,
 * Copyright (C) 2017-2023 Mateusz Viste, MIT license: see LICENSE.TXT), changed for Virarth.
 * Included at the end of virsf.c: everything here is in _TEXT and dropped when VIRSF goes resident.
 */

static struct sdastruct far *getsda(void) {
  /* INT 21h AX=5D06h: DS:SI -> SDA */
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

/* requires DOS 4+ */
static struct cdsstruct far *getcds(unsigned int drive) {
  static unsigned char far *dir;
  static int ok = -1;
  static unsigned char lastdrv;
  if (ok == -1) {
    ok = 1;
    _asm {
      push si
      /* List of Lists into ES:BX */
      mov ah, 52h
      int 21h
      mov si, 21h /* 21h for DOS 3.1+, 1Bh on DOS 3.0 */
      mov ah, byte ptr es:[bx+si]
      mov lastdrv, ah
      mov si, 16h /* 16h for DOS 3.1+, 17h on DOS 3.0 */
      les bx, es:[bx+si]
      mov word ptr dir+2, es
      mov word ptr dir, bx
      pop si
    }
    /* some OSes (at least OS/2) set the CDS pointer to FFFF:FFFF */
    if (dir == (unsigned char far *) -1l) ok = 0;
  }
  if (ok == 0) return(NULL);
  if (drive >= lastdrv) return(NULL);
  /* CDS entry size: 0x51 on DOS 3.x, 0x58 on DOS 4+ */
  return((struct cdsstruct __far *)((unsigned char __far *)dir + (drive * 0x58 /*currdir_size*/)));
}

static void outmsg(char *s) {
  _asm {
    mov ah, 9h
    mov dx, s   /* small model: 's' is an offset in DS */
    int 21h
  }
}

static void zerobytes(void *obj, unsigned short l) {
  unsigned char *o = obj;
  while (l-- != 0) {
    *o = 0;
    o++;
  }
}

#define ARGFL_QUIET 1
#define ARGFL_UNLOAD 4

struct argstruct {
  int argc;
  char **argv;
  unsigned char flags;
  unsigned char drive; /* the drive to map (2 = C:, ...), or 0xff for the last free one */
};

/* "VIRSF [X:] [/Q]" or "VIRSF /U [/Q]" */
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

/* returns the segment or 0; 'last fit' to avoid fragmentation */
static unsigned short allocseg(unsigned short sz) {
  unsigned short volatile res = 0;
  sz += 15;
  sz >>= 4;
  _asm {
    push cx
    mov ax, 5800h /* get strategy */
    int 21h
    mov cx, ax
    mov ax, 5801h /* set strategy */
    mov bx, 2     /* 'last fit' (BH must be 0 on DOS 6.22) */
    int 21h
    mov ah, 48h
    mov bx, sz
    int 21h
    jc failed
    mov res, ax
    failed:
    mov ax, 5801h
    mov bx, cx
    int 21h
    pop cx
  }
  return(res);
}

static void freeseg(unsigned short segm) {
  _asm {
    mov ah, 49h
    mov es, segm
    int 21h
  }
}

/* the "MVet" signature near the start of a VIRSF interrupt handler, or NULL */
static unsigned char far *findsig(unsigned char far *p) {
  int i;
  for (i = 0; i < 64; i++, p++) {
    if ((p[0] == 'M') && (p[1] == 'V') && (p[2] == 'e') && (p[3] == 't')) return(p);
  }
  return(NULL);
}

/* patch the TSR handlers to use the new DS */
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

/* free INT 2Fh multiplex id in C0..FF (0 if none), or the loaded VIRSF's id with *presentflag set */
static unsigned char findfreemultiplex(unsigned char *presentflag) {
  unsigned char id = 0, freeid = 0, pflag = 0;
  _asm {
    mov id, 0C0h
    checkid:
    xor al, al   /* installation check */
    mov ah, id
    int 2Fh
    test al, al
    jnz notfree
    mov freeid, ah
    jmp checknextid
    notfree:
    /* VIRSF answers AL=FF BX=5652h CX=7EAh */
    cmp al, 0ffh
    jne checknextid
    cmp bx, 5652h
    jne checknextid
    cmp cx, 7eah
    jne checknextid
    mov ah, id
    mov freeid, ah
    mov pflag, 1
    jmp gameover
    checknextid:
    inc id
    jnz checkid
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
  unsigned short volatile newdataseg;

  for (i = 0; i < 26; i++) glob_data.ldrv[i] = 0xff;

  zerobytes(&args, sizeof(args));
  args.argc = argc;
  args.argv = argv;
  if (parseargv(&args) != 0) {
    #include "msg\\help.c"
    return(1);
  }

  /* DOS 5.0+ */
  _asm {
    mov ax, 3306h
    int 21h
    mov tmpflag, bl
    inc al /* AL=FF: unsupported function */
    jnz done
    mov tmpflag, 0
    done:
  }
  if (tmpflag < 5) {
    #include "msg\\unsupdos.c"
    return(1);
  }

  /* may a network redirector be installed? */
  _asm {
    mov tmpflag, 0
    mov ax, 1100h
    int 2Fh
    dec ax /* AX=1: not ok to install */
    jnz goodtogo
    mov tmpflag, 1
    goodtogo:
  }
  if (tmpflag != 0) {
    #include "msg\\noredir.c"
    return(1);
  }

  if ((args.flags & ARGFL_UNLOAD) != 0) {
    unsigned char virsfid;
    unsigned short myseg, myoff, mydataseg;
    struct tsrshareddata far *tsrdata;

    virsfid = findfreemultiplex(&tmpflag);
    if (tmpflag == 0) {
      #include "msg\\notload.c"
      return(1);
    }
    /* still on top of the INT 2Fh chain? */
    _asm {
      push ax
      push bx
      push es
      mov ax, 352Fh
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
    _asm {
      push ax
      push bx
      push cx
      pushf
      mov ah, virsfid
      mov al, 1
      mov cx, 5652h
      mov myseg, 0ffffh
      int 2Fh /* AX=0, BX:CX = TSR data */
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
    /* INT 28h must still be on top too */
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
    for (i = 0; i < 26; i++) {
      if (tsrdata->ldrv[i] == 0xff) continue;
      cds = getcds(i);
      if (cds != NULL) cds->flags = 0;
    }
    freeseg(mydataseg);
    freeseg(tsrdata->pspseg);
    if ((args.flags & ARGFL_QUIET) == 0) {
      #include "msg\\unloaded.c"
    }
    return(0);
  }

  /* virarth-rpc present? (an empty port reads FFh) */
  _asm {
    push dx
    mov dx, RPC_STAT
    in al, dx
    mov tmpflag, al
    pop dx
  }
  if (tmpflag == 0xff) {
    if ((args.flags & ARGFL_QUIET) == 0) {
      #include "msg\\nodev.c"
    }
    return(1);
  }

  _asm {
    mov ax, 352fh;
    push es
    push bx
    int 21h
    mov word ptr [glob_data + GLOB_DATOFF_PREV2FHANDLERSEG], es
    mov word ptr [glob_data + GLOB_DATOFF_PREV2FHANDLEROFF], bx
    pop bx
    pop es
  }

  glob_multiplexid = findfreemultiplex(&tmpflag);
  if (tmpflag != 0) {
    #include "msg\\alrload.c"
    return(1);
  } else if (glob_multiplexid == 0) {
    #include "msg\\nomultpx.c"
    return(1);
  }

  /* the drive asked for, else the last free one (D: or higher) */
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
  if (drverr == 0) glob_data.ldrv[args.drive] = 2; /* host ignores the remote drive */
  else args.drive = 0;

  newdataseg = allocseg(DATASEGSZ);
  if (newdataseg == 0) {
    #include "msg\\memfail.c"
    return(1);
  }

  /* copy DS into the new segment and switch DS/SS to it */
  _asm {
    push es
    push cx
    push si
    push di
    pushf
    mov cx, DATASEGSZ
    xor si, si
    xor di, di
    cld
    mov es, newdataseg
    rep movsb
    /* old ES into AX */
    popf
    pop di
    pop si
    pop cx
    pop ax
    push es
    push es
    pop ds
    pop ss
    push ax
    pop es
  }

  if (updatetsrds() != 0) {
    #include "msg\\relfail.c"
    freeseg(newdataseg);
    return(1);
  }

  glob_sdaptr = getsda();

  /* HELLO: send the code page, get the host's local time */
  {
    unsigned short *ax;
    unsigned char *answer;
    unsigned short cp = 437, year, len;
    unsigned char mon, day, hour, min, sec;
    _asm {
      mov ax, 6601h   /* BX = active code page */
      int 21h
      jc nocp
      mov cp, bx
      nocp:
    }
    ((unsigned short *)(glob_pktdrv_sndbuff + 60))[0] = cp;
    glob_pktdrv_sndbuff[62] = 'V';  /* "V2": asks for the flags byte */
    glob_pktdrv_sndbuff[63] = '2';
    len = sendquery(AL_HELLO, args.drive, 4, &answer, &ax);
    if ((len != 7) && (len != 8)) {
      #include "msg\\nohost.c"
      freeseg(newdataseg);
      return(1);
    }
    if (len == 8) shared = answer[7] & 1;
    year = ((unsigned short *)answer)[0];
    mon = answer[2]; day = answer[3]; hour = answer[4]; min = answer[5]; sec = answer[6];
    _asm {
      mov ah, 2Bh     /* set date */
      mov cx, year
      mov dh, mon
      mov dl, day
      int 21h
      mov ah, 2Dh     /* set time */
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
    /* no drive; VIRSF stays resident for the shutdown */
    glob_data.ldrv[args.drive] = 0xff;
    if ((args.flags & ARGFL_QUIET) == 0) {
      #include "msg\\noshare.c"
    }
  } else {
  /* PHY too, otherwise MS-DOS 6.0 ignores the drive */
  cds = getcds(args.drive);
  cds->flags = CDSFLAG_NET | CDSFLAG_PHY;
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

  _asm {
    mov ah, 62h
    int 21h
    mov word ptr [glob_data + GLOB_DATOFF_PSPSEG], bx
  }

  /* free the environment */
  _asm {
    mov es, word ptr [glob_data + GLOB_DATOFF_PSPSEG]
    mov es, es:[2Ch]
    mov ah, 49h
    int 21h
  }

  _asm {
    cli
    mov ax, 252fh
    push ds
    push dx
    push cs
    pop ds
    mov dx, offset inthandler
    int 21h
    pop dx
    pop ds
    sti
  }

  /* INT 28h (DOS idle): polls the host for shutdown */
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

  /* go resident keeping only the PSP and BEGTEXT; data lives in newdataseg */
  _asm {
    mov ax, 3100h
    mov dx, offset begtextend
    add dx, 256    /* PSP */
    add dx, 15
    shr dx, 4
    int 21h
  }

  return(0);
}
