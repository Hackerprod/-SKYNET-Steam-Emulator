// Class accessors: get and set on a receiver typed with the class, on a receiver typed with an interface the class
// implements, and as a static accessor through the class name.
import { eq, summarize } from "../lib/check";

interface Sized {
    size: number;
}

class Box implements Sized {
    private inner: number = 1;
    static made: number = 0;
    private static counter: number = 5;

    get size(): number {
        return this.inner * 10;
    }

    set size(value: number) {
        this.inner = value;
    }

    static get total(): number {
        return Box.counter;
    }

    static set total(value: number) {
        Box.counter = value + 1;
        Box.made = Box.made + 1;
    }
}

function grow(s: Sized): number {
    s.size = s.size + 10;
    return s.size;
}

export async function run(): Promise<string> {
    const box = new Box();
    eq("getter on the class type", box.size, 10);
    box.size = 4;
    eq("setter on the class type", box.size, 40);
    const sized: Sized = new Box();
    eq("getter through an interface", sized.size, 10);
    eq("setter and getter through an interface", grow(sized), 200);
    eq("static getter", Box.total, 5);
    Box.total = 9;
    eq("static setter", Box.total, 10);
    return summarize();
}
