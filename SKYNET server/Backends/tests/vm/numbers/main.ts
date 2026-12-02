// Number semantics of `/`, `%` and the bitwise operators between values the compiler infers as integers (integer
// literals, `.length`, integer-literal members). They follow JavaScript, not C#. Each check names the shape because the
// result used to depend on how the compiler inferred the operands.
import { json } from "../../../framework/backend";
import { eq, summarize } from "../lib/check";

const BIG = 3000000000;

// A function declared with `number` parameters: the same arithmetic with explicitly typed operands.
function div(a: number, b: number): number {
    return a / b;
}

// Dotted-quad text of an IPv4 address held in a number (the GC lobby script decodes server addresses this way).
function ipText(value: number): string {
    return ((value >>> 24) & 255) + "." + ((value >>> 16) & 255) + "." + ((value >>> 8) & 255) + "." + (value & 255);
}

export async function run(): Promise<string> {
    // Division of inferred integers is not truncated.
    eq("literal 7 / 2", 7 / 2, 3.5);
    eq("literal -7 / 2", -7 / 2, -3.5);
    eq("integer constant above 32 bits", Math.floor((BIG / 7) * 10), 4285714285);
    eq("array length", [1, 2, 3].length / 2, 1.5);
    eq("string length", "abcdefg".length / 2, 3.5);
    eq("integer-literal array element", [9, 4][0] / 2, 4.5);
    eq("integer-literal object member", { n: 9 }.n / 2, 4.5);
    eq("typed number operands", div(7, 2), 3.5);
    eq("fraction prints with String()", String(7 / 2), "3.5");
    eq("a fraction is not an integer", Number.isInteger(7 / 2), false);
    eq("an exact quotient is an integer", Number.isInteger(6 / 3), true);
    eq("typeof of a quotient", typeof (7 / 2), "number");

    // An exact quotient is the same number as the integer: equality, Map keys, indexOf.
    const byKey = new Map<number, string>().set(2, "two");
    eq("exact quotient === integer", 6 / 3 === 2, true);
    eq("exact quotient 21 / 7", 21 / 7, 3);
    eq("exact quotient finds a Map key", byKey.get(6 / 3), "two");
    eq("fraction misses a Map key", byKey.get(7 / 2), undefined);
    eq("exact quotient in indexOf", [1, 2, 3].indexOf(6 / 3), 1);
    eq("exact quotient in includes", [1, 2, 3].includes(6 / 3), true);

    // Whole-number idioms.
    eq("Math.floor of a quotient", Math.floor(7 / 2), 3);
    eq("Math.floor of a negative quotient", Math.floor(-7 / 2), -4);
    eq("Math.trunc of a negative quotient", Math.trunc(-7 / 2), -3);
    eq("| 0 truncates toward zero", ((-7 / 2) | 0) + ((7 / 2) | 0), 0);
    eq("seconds from milliseconds", Math.floor(1781918434515 / 1000), 1781918434);
    eq("page count", Math.ceil(95 / 10), 10);
    eq("last page size", 95 % 10, 5);
    eq("level from experience", Math.floor(12345 / 1000) + 1, 13);
    eq("percent", (7 * 100) / 10, 70);
    eq("rounded percent", Math.round((2 * 100) / 3), 67);

    // Remainder stays exact for any 64-bit integer; the sign follows the dividend.
    eq("remainder", 7 % 4, 3);
    eq("remainder of a negative dividend", -7 % 2, -1);
    eq("remainder as a rotation index", [0, 1, 2, 3, 4, 5, 6].map((i) => i % 5).join(""), "0123401");
    const hugeId = json.parse("7656119800000000123");
    eq("remainder of an integer above 2^53", hugeId % 1000, 123);
    eq("remainder of a string length", "abcde".length % 4, 1);
    const negativeZero = -4 % 2;
    eq("-4 % 2 equals 0", negativeZero, 0);
    eq("-4 % 2 is -0", 1 / negativeZero, -Infinity);

    // Division by zero is a value, not a fault.
    const zero = 0;
    eq("literal 7 / 0", 7 / 0, Infinity);
    eq("literal -7 / 0", -7 / 0, -Infinity);
    eq("constant / 0", 7 / zero, Infinity);
    eq("typed number / 0", div(-7, 0), -Infinity);
    const nan = 0 / 0;
    eq("0 / 0 is NaN", nan === nan, false);
    const remainderOfZero = 7 % 0;
    eq("x % 0 is NaN", remainderOfZero === remainderOfZero, false);

    // Compound assignment.
    let total = 100;
    for (let i = 0; i < 3; i++) {
        total /= 2;
    }
    eq("/= on a let", total, 12.5);
    const member: { n: number } = { n: 9 };
    member.n /= 2;
    eq("/= on a number member", member.n, 4.5);
    const elements: number[] = [9];
    elements[0] %= 4;
    eq("%= on a number element", elements[0], 1);
    let steps = 0;
    for (let at = 0; at < 10; at += 10 / 4) {
        steps++;
    }
    eq("fractional loop step", steps, 4);

    // bigint division is integer division and keeps its own class.
    eq("bigint division", 7n / 2n === 3n, true);
    eq("bigint negative division", -7n / 2n === -3n, true);
    eq("bigint remainder", 7n % 2n === 1n, true);

    // Bitwise operators work on 32 bits (ToInt32) for numbers.
    eq("| 0 wraps modulo 2^32", 3e10 | 0, -64771072);
    eq("& and |", (255 & 15) + (0xf0 | 0x0f) + (5 ^ 3), 276);
    eq("shifts", (1 << 4) + (-16 >> 2) + (0xffffffff >>> 28), 27);
    const wide = json.parse('{"a":4294967295,"b":3.232235777e9,"c":1099511627781}');
    eq("& 255 of a 32-bit integer", wide.a & 255, 255);
    eq("& 255 of an integer above 32 bits", wide.c & 255, 5);

    // The lobby address decoder: every carrier of the same number.
    eq("ip from a literal", ipText(3232235777), "192.168.1.1");
    eq("ip from a 64-bit integer", ipText(json.parse("3232235777")), "192.168.1.1");
    eq("ip from a double", ipText(wide.b), "192.168.1.1");
    eq("ip from a small integer", ipText(16909060), "1.2.3.4");
    eq("ip from a negative 32-bit integer", ipText(-1062731519), "192.168.1.1");

    // Number to text is ECMAScript Number::toString whatever the host culture (RT-33): "." as the separator, the words
    // Infinity and NaN, the exponent form from 1e21 and below 1e-6, and no sign for -0.
    const half = json.parse("3.5");
    const zeroValue = json.parse("0");
    eq("fraction in a concatenation", "" + half, "3.5");
    eq("fraction in a template", `${half}`, "3.5");
    eq("Infinity in a concatenation", "" + 1 / zeroValue, "Infinity");
    eq("-Infinity in a template", `${-1 / zeroValue}`, "-Infinity");
    eq("NaN in a concatenation", "" + 0 / zeroValue, "NaN");
    eq("1e21 is written with an exponent", "" + json.parse("1e21"), "1e+21");
    eq("1e-7 is written with an exponent", "" + json.parse("1e-7"), "1e-7");
    eq("-0 has no sign", "" + json.parse("-0"), "0");
    const keyed: any = {};
    keyed[1e21] = 1;
    keyed[1.5] = 2;
    eq("numeric object keys", JSON.stringify(keyed), '{"1e+21":1,"1.5":2}');

    return summarize();
}
