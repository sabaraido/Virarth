/*
 * This file is part of VIRSF, Virarth's shared folder for DOS, based on EtherDFS
 * (http://etherdfs.sourceforge.net, Copyright (C) 2017 Mateusz Viste, MIT license: see LICENSE.TXT).
 *
 * Contains all global variables used by VIRSF. Changed from EtherDFS: no packet driver, one buffer for the
 * request and its answer (VIRSF talks to the host through Virarth's QEMU device virarth-rpc, ports 5F0h-5F3h).
 */

#ifndef GLOBALS_SENTINEL
#define GLOBALS_SENTINEL

/* required size (in bytes) of the data segment - this must be big enough as to accomodate all "DATA"
 * segments AND the stack, which will be located at the very end of the data segment. It must hold at least
 * the stack of the transient code too (-k in build.ps1), since that code switches to it. Check virsf.map
 * (DGROUP's size) after changing FRAMESIZE. */
#define DATASEGSZ 6656

/* a few globals useful only for debug messages */
#if DEBUGLEVEL > 0
static unsigned short dbg_xpos = 0;
static unsigned short far *dbg_VGA = (unsigned short far *)(0xB8000000l);
static unsigned char dbg_hexc[16] = "0123456789ABCDEF";
#define dbg_startoffset 80*16
#endif

/* whenever the tsrshareddata structure changes, offsets below MUST be
 * adjusted (these are required by assembly routines) */
#define GLOB_DATOFF_PREV2FHANDLERSEG 0
#define GLOB_DATOFF_PREV2FHANDLEROFF 2
#define GLOB_DATOFF_PSPSEG 4
static struct tsrshareddata {
/*offs*/
/*  0 */ unsigned short prev_2f_handler_seg; /* seg:off of the previous 2F handler */
/*  2 */ unsigned short prev_2f_handler_off; /* (so I can call it for all queries  */
                                            /* that do not relate to my drive     */
/*  4 */ unsigned short pspseg;    /* segment of the program's PSP block */
/*  6 */ unsigned short unused1;   /* (EtherDFS: packet driver handle) */
/*  8 */ unsigned char unused2;    /* (EtherDFS: packet driver interrupt) */

         unsigned char ldrv[26]; /* local to remote drives mappings (0=A:, 1=B, etc */
         unsigned short prev_28_handler_seg; /* the previous INT 28h (DOS idle) handler: VIRSF asks the host */
         unsigned short prev_28_handler_off; /* there whether it wants the VM shut down */
} glob_data;

/* set by INT 2Fh 1605h (Windows starting) and cleared by 1606h (Windows ended): while Windows runs, its own
 * agent (VIRAGT16) does the shutdown and the clock, so the INT 28h handler leaves the host alone */
static unsigned char glob_inwin;
/* the BIOS tick of the last time INT 28h asked the host (once a second at most) */
static unsigned short glob_lastpoll;
/* non-zero while the INT 28h handler works (it doesn't nest) */
static unsigned char glob_in28;
/* the INT 28h handler's caller's stack while it runs on VIRSF's own */
static unsigned short glob_old28_seg;
static unsigned short glob_old28_off;

/* The request, then its answer: bytes 56..59 are the header (protocol version, sequence, drive and AL going
 * out; version, sequence and AX coming back), the arguments or the answer's data start at 60 (EtherDFS'
 * layout, minus its Ethernet header in 0..55, which stays unused). */
static unsigned char glob_pktdrv_sndbuff[FRAMESIZE];

static unsigned char glob_reqdrv;  /* the requested drive, set by the INT 2F *
                                    * handler and read by process2f()        */

static unsigned short glob_reqstkword; /* WORD saved from the stack (used by SETATTR) */
static struct sdastruct far *glob_sdaptr; /* pointer to DOS SDA (set by main() at *
                                           * startup, used later by process2f()   */

/* seg:off addresses of the old (DOS) stack */
static unsigned short glob_oldstack_seg;
static unsigned short glob_oldstack_off;

/* the INT 2F "multiplex id" registerd by VIRSF */
static unsigned char glob_multiplexid;

/* an INTPACK structure used to store registers as set when INT2F is called */
static union INTPACK glob_intregs;


#endif
