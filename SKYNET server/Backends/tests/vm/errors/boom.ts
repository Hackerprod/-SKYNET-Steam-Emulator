// Error classes declared in one file, thrown and tested in another (RT-12).
export class Boom extends Error {
    code: number = 0;

    constructor(code: number, message: string) {
        super(message);
        this.code = code;
    }
}

export class SubBoom extends Boom {}

export function explode(code: number): void {
    throw new Boom(code, `boom ${code}`);
}

export function explodeSub(): void {
    throw new SubBoom(7, "sub");
}

export function isBoom(value: any): boolean {
    return value instanceof Boom;
}
