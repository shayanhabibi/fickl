module Greeting

open Partas.Solid

type UserName = string

[<SolidComponent>]
let Greeting (name: UserName) =
    div (class' = "greeting") {
        span () { name }
    }
