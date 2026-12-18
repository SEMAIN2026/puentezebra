import { NextResponse } from "next/server";
import { timingSafeEqual } from "node:crypto";
import { envValue } from "@/lib/env";

export const runtime = "nodejs";
export const dynamic = "force-dynamic";

// Puente QZ para Paquetexpress: protegido SOLO con su propia contraseña
// (variable PAQUETEXPRESS_BAT_PASSWORD en Vercel), no con el login admin.
// El .bat redirige el QZ local (8181/8182) de la otra PC al servidor.
const BAT_B64 = "QGVjaG8gb2ZmCmNoY3AgNjUwMDEgPm51bAp0aXRsZSBQdWVudGVaZWJyYSAtIFFaIFRyYXkgcGFyYSBQYXF1ZXRleHByZXNzCm5ldCBzZXNzaW9uID5udWwgMj4mMQppZiAlZXJyb3JsZXZlbCUgbmVxIDAgKAogIGVjaG8gUGlkaWVuZG8gcGVybWlzb3MgZGUgYWRtaW5pc3RyYWRvci4uLgogIHBvd2Vyc2hlbGwgLUNvbW1hbmQgIlN0YXJ0LVByb2Nlc3MgJyV+ZjAnIC1WZXJiIFJ1bkFzIgogIGV4aXQgL2IKKQplY2hvIENvbmVjdGFuZG8gUVogVHJheSBsb2NhbCAoODE4MS84MTgyKSBjb24gbGEgUEMgc2Vydmlkb3IgMTkyLjE2OC44OC44OS4uLgpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IGRlbGV0ZSB2NHRvdjQgbGlzdGVucG9ydD04MTgxIGxpc3RlbmFkZHJlc3M9MTI3LjAuMC4xID5udWwgMj4mMQpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IGRlbGV0ZSB2NHRvdjQgbGlzdGVucG9ydD04MTgyIGxpc3RlbmFkZHJlc3M9MTI3LjAuMC4xID5udWwgMj4mMQpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IGFkZCB2NHRvdjQgbGlzdGVucG9ydD04MTgxIGxpc3RlbmFkZHJlc3M9MTI3LjAuMC4xIGNvbm5lY3Rwb3J0PTkxODEgY29ubmVjdGFkZHJlc3M9MTkyLjE2OC44OC44OQpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IGFkZCB2NHRvdjQgbGlzdGVucG9ydD04MTgyIGxpc3RlbmFkZHJlc3M9MTI3LjAuMC4xIGNvbm5lY3Rwb3J0PTkxODIgY29ubmVjdGFkZHJlc3M9MTkyLjE2OC44OC44OQplY2hvLgplY2hvIExpc3RvLiBBaG9yYSBhYnJlIFBhcXVldGV4cHJlc3MgeSBtYW5kYSBpbXByaW1pciBsYSBndWlhLgplY2hvIExhIGltcHJlc29yYSBxdWUgZGViZXMgZWxlZ2lyIGVzOiBaRGVzaWduZXIgWkQyMjAtMjAzZHBpIFpQTAplY2hvLgpuZXRzaCBpbnRlcmZhY2UgcG9ydHByb3h5IHNob3cgdjR0b3Y0CmVjaG8uCnBhdXNlCg==";

function passwordOk(given: string): boolean {
  const expected = envValue("PAQUETEXPRESS_BAT_PASSWORD");
  if (!expected || !given) return false;
  const a = Buffer.from(given);
  const b = Buffer.from(expected);
  if (a.length !== b.length) return false;
  return timingSafeEqual(a, b);
}

function batResponse() {
  const data = Buffer.from(BAT_B64, "base64");
  return new Response(data, {
    status: 200,
    headers: {
      "Content-Type": "application/octet-stream",
      "Content-Length": String(data.length),
      "Content-Disposition":
        'attachment; filename="PuenteZebra_QZ_Paquetexpress.bat"',
      "Cache-Control": "no-store",
    },
  });
}

export async function POST(req: Request) {
  let password = "";
  try {
    const body = await req.json();
    password = String(body?.password ?? "");
  } catch {
    password = "";
  }
  if (!passwordOk(password)) {
    return NextResponse.json({ error: "Contraseña incorrecta" }, { status: 401 });
  }
  return batResponse();
}

export async function GET() {
  return NextResponse.json({ error: "No autorizado" }, { status: 401 });
}
